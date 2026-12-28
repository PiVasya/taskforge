using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace TaskForge.SupportBot;

public sealed class Worker(ILogger<Worker> logger, IHttpClientFactory httpClientFactory, IConfiguration cfg, AiAccessDigestAggregator aiAccess, DiscordIntegration discord) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private TelegramBotClient? _bot;
    private volatile bool _telegramReady;
    private long _supportGroupId;
    private long _aiAccessChatId;
    private readonly ConcurrentDictionary<string, byte> _deliveredClusterEvents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _deliveredClusterSemantics = new(StringComparer.Ordinal);
    private readonly object _clusterSemanticGate = new();

    public bool TelegramReady => _telegramReady;

    public async Task<bool> SendClusterEventAsync(ClusterEventNotification evt, CancellationToken ct)
    {
        if (evt.Kind is "ha.container_start_failed" or "ha.container_recreate_failed" or "ha.container_reconcile_failed")
            return true;
        if (_bot == null || _supportGroupId == 0) return false;
        var eventId = evt.Id?.Trim() ?? string.Empty;
        if (eventId.Length > 0 && _deliveredClusterEvents.ContainsKey(eventId)) return true;

        var semanticKey = ClusterNotificationFormatter.SemanticKey(evt);
        if (!ReserveClusterSemantic(semanticKey, DateTimeOffset.UtcNow)) return true;
        try
        {
            var text = ClusterNotificationFormatter.Format(evt);
            await _bot.SendTextMessageAsync(_supportGroupId, text, parseMode: ParseMode.Html, cancellationToken: ct);
        }
        catch
        {
            ReleaseClusterSemantic(semanticKey);
            throw;
        }

        if (eventId.Length > 0)
        {
            _deliveredClusterEvents.TryAdd(eventId, 0);
            if (_deliveredClusterEvents.Count > 5000) _deliveredClusterEvents.Clear();
        }
        return true;
    }

    private bool ReserveClusterSemantic(string? key, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(key)) return true;
        lock (_clusterSemanticGate)
        {
            foreach (var stale in _deliveredClusterSemantics.Where(x => now - x.Value > TimeSpan.FromMinutes(10)).Select(x => x.Key).ToArray())
                _deliveredClusterSemantics.Remove(stale);
            if (_deliveredClusterSemantics.TryGetValue(key, out var previous) && now - previous < TimeSpan.FromMinutes(3)) return false;
            _deliveredClusterSemantics[key] = now;
            return true;
        }
    }

    private void ReleaseClusterSemantic(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        lock (_clusterSemanticGate) _deliveredClusterSemantics.Remove(key);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var token = FirstNonEmpty(
            cfg["Telegram:BotToken"],
            cfg["SUPPORT_BOT_TOKEN"],
            cfg["TELEGRAM_BOT_TOKEN"]);
        var groupIdRaw = FirstNonEmpty(
            cfg["Telegram:SupportGroupId"],
            cfg["SupportBot:GroupId"],
            cfg["SUPPORT_BOT_GROUP_ID"],
            cfg["TELEGRAM_SUPPORT_GROUP_ID"]);

        if (string.IsNullOrWhiteSpace(token))
        {
            logger.LogWarning("Telegram is disabled: bot token is missing. Discord gateway and delivery remain available if configured.");
        }
        else
        {
        if (!long.TryParse(groupIdRaw, out _supportGroupId) || _supportGroupId == 0)
        {
            _supportGroupId = 0;
            logger.LogWarning("Telegram support group id is not configured or invalid. Private Telegram features remain available, but support group relay is disabled.");
        }

        var aiChatRaw = FirstNonEmpty(
            cfg["AiAccessTelemetry:ChatId"],
            cfg["AI_ACCESS_TELEMETRY_CHAT_ID"]);
        if (!long.TryParse(aiChatRaw, out _aiAccessChatId) || _aiAccessChatId == 0)
        {
            _aiAccessChatId = _supportGroupId;
        }

        var bot = new TelegramBotClient(token);
        try
        {
            await bot.GetMeAsync(cancellationToken: stoppingToken);
            await bot.DeleteWebhookAsync(cancellationToken: stoppingToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Telegram bot startup validation failed. Exception type: {ExceptionType}", ex.GetType().Name);
            throw;
        }

        var receiverOptions = new ReceiverOptions { AllowedUpdates = Array.Empty<UpdateType>() };
        _bot = bot;
        bot.StartReceiving(HandleUpdateAsync, HandleErrorAsync, receiverOptions, cancellationToken: stoppingToken);
        _telegramReady = true;
        logger.LogInformation("Support Telegram bot started. Support group id: {GroupId}", _supportGroupId);

        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SendPendingUserMessagesToGroupAsync(stoppingToken);
                await ForwardPendingAdminRepliesToUsersAsync(stoppingToken);
                await SendAiAccessDigestIfDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError("Support bot polling iteration failed.");
            }

            await Task.Delay(TimeSpan.FromSeconds(PollIntervalSeconds()), stoppingToken);
        }
        _telegramReady = false;
        _bot = null;
    }


    private async Task SendAiAccessDigestIfDueAsync(CancellationToken ct)
    {
        if (_bot == null || _aiAccessChatId == 0 || !cfg.GetValue("AiAccessTelemetry:Enabled", true)) return;

        var lease = aiAccess.TryPrepareDigest(DateTimeOffset.UtcNow);
        if (lease == null) return;

        try
        {
            var text = aiAccess.BuildTelegramDigest(lease);
            await _bot.SendTextMessageAsync(_aiAccessChatId, text, cancellationToken: ct);
            aiAccess.MarkSent(lease, DateTimeOffset.UtcNow);
            logger.LogInformation("AI access telemetry digest sent to Telegram. events={EventCount} pending={Pending}", lease.Count, aiAccess.PendingCount);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            aiAccess.MarkFailed(DateTimeOffset.UtcNow);
            logger.LogWarning("Failed to send AI access telemetry digest to Telegram.");
        }
    }

    private async Task SendPendingUserMessagesToGroupAsync(CancellationToken ct)
    {
        if (_bot == null || _supportGroupId == 0) return;
        var support = SupportClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/internal/support/telegram/pending-user-messages");
        AddInternalKey(request);
        using var response = await support.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("Failed to load pending support messages. Status: {Status}", response.StatusCode);
            return;
        }

        var messages = await response.Content.ReadFromJsonAsync<List<PendingUserMessageDto>>(JsonOptions, ct) ?? new();
        foreach (var msg in messages)
        {
            var text = FormatGroupUserMessage(msg);
            var sent = await _bot.SendTextMessageAsync(_supportGroupId, text, cancellationToken: ct);
            using var mark = new HttpRequestMessage(HttpMethod.Post, $"api/internal/support/telegram/messages/{msg.MessageId}/mark-sent")
            {
                Content = JsonContent.Create(new TelegramMarkMessageRequest(_supportGroupId, sent.MessageId), options: JsonOptions)
            };
            AddInternalKey(mark);
            using var markResponse = await support.SendAsync(mark, ct);
            if (!markResponse.IsSuccessStatusCode)
            {
                logger.LogWarning("Failed to mark support message {MessageId} as sent to Telegram. Status: {Status}", msg.MessageId, markResponse.StatusCode);
            }
        }
    }

    private async Task ForwardPendingAdminRepliesToUsersAsync(CancellationToken ct)
    {
        if (_bot == null && !discord.Configured) return;
        var support = SupportClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/internal/support/telegram/pending-admin-replies");
        AddInternalKey(request);
        using var response = await support.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("Failed to load pending support replies. Status: {Status}", response.StatusCode);
            return;
        }

        var replies = await response.Content.ReadFromJsonAsync<List<PendingAdminReplyDto>>(JsonOptions, ct) ?? new();
        foreach (var reply in replies)
        {
            if (reply.UserId == null)
            {
                await MarkAdminReplyUnavailableAsync(reply.MessageId, ct);
                continue;
            }

            var (contact, lookupFailed) = await LoadMessengerContactByUserIdAsync(reply.UserId.Value, ct);
            if (lookupFailed) continue;
            if (contact == null || !contact.Linked)
            {
                await MarkAdminReplyUnavailableAsync(reply.MessageId, ct);
                continue;
            }

            if (contact.PrimaryMessenger == "discord")
            {
                if (string.IsNullOrWhiteSpace(contact.DiscordUserId))
                {
                    await MarkDiscordReplyAsync(reply.MessageId, "mark-unavailable", ct);
                    continue;
                }
                if (!discord.Configured) continue;
                var result = await discord.SendTextAsync(contact.DiscordUserId, FormatPrivateAdminReply(reply), ct);
                if (result.Success)
                    await MarkDiscordReplyAsync(reply.MessageId, "mark-delivered", ct);
                else if (result.PermanentFailure)
                    await MarkDiscordReplyAsync(reply.MessageId, "mark-unavailable", ct);
                else
                    logger.LogWarning("Discord reply delivery for message {MessageId} failed. code={Code}", reply.MessageId, result.ErrorCode);
                continue;
            }

            if (_bot == null || contact.TelegramChatId == null) continue;
            Message sent;
            try
            {
                sent = await _bot.SendTextMessageAsync(contact.TelegramChatId.Value, FormatPrivateAdminReply(reply), cancellationToken: ct);
            }
            catch (ApiRequestException error) when (error.ErrorCode == 403)
            {
                await MarkAdminReplyUnavailableAsync(reply.MessageId, ct, "recipient-forbidden");
                logger.LogWarning("Support reply {MessageId} cannot be delivered: Telegram rejected the recipient (403).", reply.MessageId);
                continue;
            }
            using var mark = new HttpRequestMessage(HttpMethod.Post, $"api/internal/support/telegram/admin-replies/{reply.MessageId}/mark-delivered")
            {
                Content = JsonContent.Create(new TelegramMarkMessageRequest(contact.TelegramChatId.Value, sent.MessageId), options: JsonOptions)
            };
            AddInternalKey(mark);
            using var markResponse = await support.SendAsync(mark, ct);
            if (!markResponse.IsSuccessStatusCode)
                logger.LogWarning("Failed to mark Telegram support reply {MessageId} as delivered. Status: {Status}", reply.MessageId, markResponse.StatusCode);
        }
    }

    private async Task MarkDiscordReplyAsync(Guid messageId, string state, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"api/internal/support/discord/admin-replies/{messageId}/{state}");
        AddInternalKey(request);
        using var response = await SupportClient().SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            logger.LogWarning("Failed to mark Discord reply {MessageId} as {State}: {Status}", messageId, state, response.StatusCode);
    }

    private async Task<(MessengerContactDto? Contact, bool LookupFailed)> LoadMessengerContactByUserIdAsync(Guid userId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/internal/integrations/messengers/users/{userId}");
        AddInternalKey(request);
        try
        {
            using var response = await IdentityClient().SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound) return (null, false);
            if (!response.IsSuccessStatusCode) return (null, true);
            return (await response.Content.ReadFromJsonAsync<MessengerContactDto>(JsonOptions, ct), false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning("Failed to resolve preferred messenger for support reply {UserId}", userId);
            return (null, true);
        }
    }

    public async Task<PasswordRecoveryDeliveryResult> SendPasswordRecoveryCodeAsync(
        PasswordRecoveryDeliveryRequest request,
        CancellationToken ct)
    {
        var bot = _bot;
        if (bot == null)
        {
            return PasswordRecoveryDeliveryResult.TelegramNotReady;
        }

        var lifetimeMinutes = Math.Clamp(request.LifetimeMinutes, 3, 30);
        var accountName = string.IsNullOrWhiteSpace(request.AccountName)
            ? "Пользователь TaskForge"
            : request.AccountName.Trim();
        var login = string.IsNullOrWhiteSpace(request.Login)
            ? "не указан"
            : request.Login.Trim();

        var text =
            "🔐 Восстановление аккаунта TaskForge\n\n" +
            $"Аккаунт: {accountName}\n" +
            $"Логин: {login}\n" +
            $"Код восстановления: {request.VerificationCode}\n\n" +
            $"Код действует {lifetimeMinutes} мин. Никому его не сообщайте.\n" +
            "Если вы не запрашивали восстановление, просто проигнорируйте это сообщение.";

        try
        {
            await bot.SendTextMessageAsync(
                request.TelegramChatId,
                text,
                cancellationToken: ct);
            logger.LogInformation("Password recovery code delivered by support-bot.");
            return PasswordRecoveryDeliveryResult.Success;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Password recovery Telegram delivery failed in support-bot. Exception type: {ExceptionType}", ex.GetType().Name);
            return PasswordRecoveryDeliveryResult.DeliveryFailed;
        }
    }

    private async Task HandleUpdateAsync(ITelegramBotClient bot, Update update, CancellationToken ct)
    {
        try
        {
            if (update.Message == null) return;
            var message = update.Message;

            if (message.Chat.Type == ChatType.Private)
            {
                await HandlePrivateMessageAsync(message, ct);
                return;
            }

            if (message.Chat.Id != _supportGroupId) return;
            if (message.ReplyToMessage == null) return;
            if (string.IsNullOrWhiteSpace(message.Text)) return;

            await HandleGroupReplyAsync(message, ct);
        }
        catch (Exception ex)
        {
            logger.LogError("Telegram update processing failed.");
        }
    }

    private async Task HandleGroupReplyAsync(Message message, CancellationToken ct)
    {
        var source = await LoadSupportMessageByTelegramIdAsync(message.ReplyToMessage!.MessageId, _supportGroupId, ct);
        if (source == null) return;

        var telegramUserId = message.From?.Id;
        if (!telegramUserId.HasValue || telegramUserId.Value == 0)
        {
            await SendTelegramResponderLinkRequiredAsync(message, anonymous: true, ct);
            return;
        }

        var responderLookup = await LoadTelegramResponderContactAsync(telegramUserId.Value, ct);
        if (responderLookup.LookupFailed)
        {
            await SendTelegramResponderLookupUnavailableAsync(message, ct);
            return;
        }

        var contact = responderLookup.Contact;
        if (contact?.UserId == null)
        {
            await SendTelegramResponderLinkRequiredAsync(message, anonymous: false, ct);
            return;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "api/internal/support/telegram/admin-reply")
        {
            Content = JsonContent.Create(new TelegramAdminReplyRequest(
                source.TicketId,
                contact.DisplayName,
                message.Text,
                message.Chat.Id,
                message.MessageId,
                source.MessageId,
                contact.UserId.Value), options: JsonOptions)
        };
        AddInternalKey(request);
        using var response = await SupportClient().SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "Failed to save Telegram admin reply for ticket {TicketId}. TaskForgeUserId={TaskForgeUserId} Status={Status}",
                source.TicketId,
                contact.UserId.Value,
                response.StatusCode);
            await _bot!.SendTextMessageAsync(
                _supportGroupId,
                $"{TelegramAuthorName(message)}, ответ не отправлен пользователю: TaskForge не смог сохранить сообщение. Попробуйте ещё раз чуть позже.",
                cancellationToken: ct);
        }
    }

    private async Task<(TelegramContactDto? Contact, bool LookupFailed)> LoadTelegramResponderContactAsync(long telegramUserId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/internal/integrations/telegram/by-chat/{telegramUserId}");
        AddInternalKey(request);
        using var response = await IdentityClient().SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return (null, false);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "Failed to resolve Telegram support responder in TaskForge. TelegramUserId={TelegramUserId} Status={Status}",
                telegramUserId,
                response.StatusCode);
            return (null, true);
        }

        return (await response.Content.ReadFromJsonAsync<TelegramContactDto>(JsonOptions, ct), false);
    }

    private async Task SendTelegramResponderLookupUnavailableAsync(Message message, CancellationToken ct)
    {
        if (_bot == null || _supportGroupId == 0) return;
        await _bot.SendTextMessageAsync(
            _supportGroupId,
            $"{TelegramAuthorName(message)}, сейчас не удалось проверить привязку Telegram к TaskForge. " +
            "Ответ пользователю не отправлен. Попробуйте ещё раз чуть позже.",
            cancellationToken: ct);
    }

    private async Task SendTelegramResponderLinkRequiredAsync(Message message, bool anonymous, CancellationToken ct)
    {
        if (_bot == null || _supportGroupId == 0) return;

        var who = TelegramAuthorName(message);
        var prefix = anonymous
            ? "Не удалось определить Telegram-аккаунт отвечающего."
            : $"{who}, этот Telegram не привязан к аккаунту TaskForge.";

        await _bot.SendTextMessageAsync(
            _supportGroupId,
            prefix + "\n\nЧтобы отвечать пользователям из Telegram, привяжите свой аккаунт: " +
            "TaskForge -> Профиль -> Интеграции -> Telegram -> Сгенерировать код, " +
            "затем отправьте боту в личные сообщения /link КОД.\n\nЭтот ответ пользователю не отправлен.",
            cancellationToken: ct);
    }

    private async Task HandlePrivateMessageAsync(Message msg, CancellationToken ct)
    {
        if (_bot == null) return;
        var text = (msg.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(text)) return;

        if (text.StartsWith("/start", StringComparison.OrdinalIgnoreCase) || text.StartsWith("/help", StringComparison.OrdinalIgnoreCase))
        {
            await _bot.SendTextMessageAsync(msg.Chat.Id,
                "Привет! Я бот поддержки TaskForge.\n\n" +
                "Привязка Telegram:\n" +
                "1) TaskForge -> Профиль -> Интеграции -> Telegram -> Сгенерировать код\n" +
                "2) Отправь мне: /link ТВОЙ_КОД\n" +
                "или просто пришли код первым сообщением.\n\n" +
                "После привязки просто пиши сюда — сообщение уйдёт в единый чат поддержки.\n" +
                "Команды:\n" +
                "/link CODE — привязать Telegram\n" +
                "/help — помощь",
                cancellationToken: ct);
            return;
        }

        if (text.StartsWith("/link", StringComparison.OrdinalIgnoreCase))
        {
            var parts = text.Split(new[] { ' ', '\n', '\t', '\r' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                await _bot.SendTextMessageAsync(msg.Chat.Id, "Напиши так: /link ТВОЙ_КОД", cancellationToken: ct);
                return;
            }

            await TryLinkByCodeAsync(msg, parts[1], ct);
            return;
        }

        if (text.StartsWith("/new", StringComparison.OrdinalIgnoreCase))
        {
            text = string.Join(' ', text.Split(' ').Skip(1)).Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                await _bot.SendTextMessageAsync(msg.Chat.Id, "Просто напиши сообщение — оно попадёт в единый чат поддержки.", cancellationToken: ct);
                return;
            }
        }

        if (LooksLikeLinkCode(text) && await LoadTelegramContactByChatIdAsync(msg.Chat.Id, ct) == null)
        {
            await TryLinkByCodeAsync(msg, text, ct);
            return;
        }

        await HandleSupportMessageAsync(msg, text, ct);
    }

    private async Task TryLinkByCodeAsync(Message msg, string codeRaw, CancellationToken ct)
    {
        if (_bot == null) return;
        var normalized = (codeRaw ?? string.Empty).Trim().ToUpperInvariant();
        if (!LooksLikeLinkCode(normalized))
        {
            await _bot.SendTextMessageAsync(msg.Chat.Id,
                "Похоже, это не код привязки. Сгенерируй код на сайте и отправь мне: /link ТВОЙ_КОД",
                cancellationToken: ct);
            return;
        }

        var payload = new TelegramConfirmRequest(normalized, msg.Chat.Id, msg.From?.Username);
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/internal/integrations/telegram/confirm")
        {
            Content = JsonContent.Create(payload, options: JsonOptions)
        };
        AddInternalKey(request);

        try
        {
            using var response = await IdentityClient().SendAsync(request, ct);
            var dto = await response.Content.ReadFromJsonAsync<TelegramConfirmResponse>(JsonOptions, ct);
            var prefix = response.IsSuccessStatusCode && dto?.Ok == true ? "✅ " : "❌ ";
            await _bot.SendTextMessageAsync(msg.Chat.Id, prefix + (dto?.Message ?? "Не удалось привязать Telegram."), cancellationToken: ct);
        }
        catch (Exception ex)
        {
            logger.LogError("Telegram link confirmation failed.");
            await _bot.SendTextMessageAsync(msg.Chat.Id, "Сервис сейчас недоступен. Попробуй позже.", cancellationToken: ct);
        }
    }

    private async Task HandleSupportMessageAsync(Message msg, string text, CancellationToken ct)
    {
        if (_bot == null) return;
        var contact = await LoadTelegramContactByChatIdAsync(msg.Chat.Id, ct);
        if (contact?.UserId == null)
        {
            await _bot.SendTextMessageAsync(msg.Chat.Id,
                "Я могу отправлять сообщения в поддержку только после привязки Telegram к TaskForge.\n\n" +
                "Сгенерируй код на сайте: Профиль -> Интеграции -> Telegram, затем отправь мне /link КОД.",
                cancellationToken: ct);
            return;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "api/internal/support/telegram/user-message")
        {
            Content = JsonContent.Create(new TelegramUserMessageRequest(contact.UserId.Value, text, false), options: JsonOptions)
        };
        AddInternalKey(request);
        using var response = await SupportClient().SendAsync(request, ct);
        if (response.IsSuccessStatusCode)
        {
            await _bot.SendTextMessageAsync(msg.Chat.Id,
                "✅ Сообщение отправлено в техподдержку.",
                cancellationToken: ct);
            return;
        }

        await _bot.SendTextMessageAsync(msg.Chat.Id, "Не удалось отправить сообщение в поддержку. Попробуй позже.", cancellationToken: ct);
    }

    private async Task<TelegramContactDto?> LoadTelegramContactByChatIdAsync(long chatId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/internal/integrations/telegram/by-chat/{chatId}");
        AddInternalKey(request);
        using var response = await IdentityClient().SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content.ReadFromJsonAsync<TelegramContactDto>(JsonOptions, ct);
    }

    private async Task<TelegramContactDto?> LoadTelegramContactByUserIdAsync(Guid userId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/internal/integrations/telegram/users/{userId}");
        AddInternalKey(request);
        using var response = await IdentityClient().SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content.ReadFromJsonAsync<TelegramContactDto>(JsonOptions, ct);
    }

    private async Task<SourceSupportMessageDto?> LoadSupportMessageByTelegramIdAsync(int telegramMessageId, long chatId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/internal/support/telegram/messages/by-telegram/{telegramMessageId}?chatId={chatId}");
        AddInternalKey(request);
        using var response = await SupportClient().SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content.ReadFromJsonAsync<SourceSupportMessageDto>(JsonOptions, ct);
    }

    private async Task MarkAdminReplyUnavailableAsync(Guid messageId, CancellationToken ct, string? reason = null)
    {
        var suffix = reason is null ? string.Empty : "?reason=" + Uri.EscapeDataString(reason);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"api/internal/support/telegram/admin-replies/{messageId}/mark-unavailable{suffix}");
        AddInternalKey(request);
        using var response = await SupportClient().SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("Failed to mark admin reply {MessageId} as unavailable. Status: {Status}", messageId, response.StatusCode);
        }
    }

    private HttpClient SupportClient() => httpClientFactory.CreateClient("support-api");

    private HttpClient IdentityClient() => httpClientFactory.CreateClient("identity-api");

    private void AddInternalKey(HttpRequestMessage request)
    {
        var key = FirstNonEmpty(
            cfg["InternalApi:Key"],
            cfg["TaskForgeInternalApi:ApiKey"],
            cfg["TaskForge:InternalKey"],
            Environment.GetEnvironmentVariable("TASKFORGE_INTERNAL_KEY"));
        if (!string.IsNullOrWhiteSpace(key)) request.Headers.TryAddWithoutValidation("X-Internal-Key", key);
    }

    private int PollIntervalSeconds() => Math.Clamp(cfg.GetValue("SupportBot:PollIntervalSeconds", 10), 2, 300);

    private static string FormatGroupUserMessage(PendingUserMessageDto msg)
    {
        var user = msg.User?.DisplayName ?? msg.User?.Login ?? msg.User?.MaskedEmail ?? msg.User?.Email ?? "Пользователь";
        var login = string.IsNullOrWhiteSpace(msg.User?.Login) ? "—" : "@" + msg.User!.Login;
        return
            "💬 Новое сообщение в поддержке\n" +
            $"Источник: {SourceLabel(msg.Source)}\n" +
            $"Пользователь: {user}\n" +
            $"Логин: {login}\n" +
            $"Email: {msg.User?.MaskedEmail ?? msg.User?.Email ?? "—"}\n\n" +
            (msg.Text ?? string.Empty);
    }

    private static string SourceLabel(string? source) => source switch
    {
        "TelegramUser" => "Telegram",
        "DiscordUser" => "Discord",
        "Web" => "Сайт",
        _ => string.IsNullOrWhiteSpace(source) ? "Сайт" : source
    };

    private static string FormatPrivateAdminReply(PendingAdminReplyDto reply)
    {
        var author = string.IsNullOrWhiteSpace(reply.AuthorName) ? "Поддержка" : reply.AuthorName.Trim();
        return $"🛠️ Ответ поддержки · {author}\n\n" + (reply.Text ?? string.Empty);
    }

    private static string TelegramAuthorName(Message message)
    {
        var firstName = message.From?.FirstName ?? string.Empty;
        var lastName = message.From?.LastName ?? string.Empty;
        var authorName = $"{firstName} {lastName}".Trim();
        return string.IsNullOrWhiteSpace(authorName) ? (message.From?.Username ?? "Admin") : authorName;
    }

    private static bool LooksLikeLinkCode(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim();
        if (t.Length < 4 || t.Length > 32) return false;
        var hasAlphaNum = false;
        foreach (var ch in t)
        {
            if (char.IsLetterOrDigit(ch))
            {
                hasAlphaNum = true;
                continue;
            }
            if (ch == '-') continue;
            return false;
        }
        return hasAlphaNum;
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.Select(x => (x ?? string.Empty).Trim()).FirstOrDefault(x => x.Length > 0);

    private static async Task WaitUntilCancelledAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private Task HandleErrorAsync(ITelegramBotClient bot, Exception exception, CancellationToken ct)
    {
        var errorMessage = exception switch
        {
            ApiRequestException apiRequestException => $"Telegram API Error: [{apiRequestException.ErrorCode}] {apiRequestException.Message}",
            _ => exception.ToString()
        };
        logger.LogError("{Error}", errorMessage);
        return Task.CompletedTask;
    }

    private sealed class PendingUserMessageDto
    {
        public Guid MessageId { get; set; }
        public Guid TicketId { get; set; }
        public string? Subject { get; set; }
        public Guid? UserId { get; set; }
        public TelegramUserDto? User { get; set; }
        public string? Text { get; set; }
        public string? Source { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
    }

    private sealed class TelegramUserDto
    {
        public Guid UserId { get; set; }
        public string? Login { get; set; }
        public string? Email { get; set; }
        public string? MaskedEmail { get; set; }
        public string? DisplayName { get; set; }
    }

    private sealed class PendingAdminReplyDto
    {
        public Guid MessageId { get; set; }
        public Guid TicketId { get; set; }
        public Guid? UserId { get; set; }
        public Guid? AuthorUserId { get; set; }
        public string? AuthorName { get; set; }
        public string? Subject { get; set; }
        public string? Text { get; set; }
        public string? Source { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
    }

    private sealed class SourceSupportMessageDto
    {
        public Guid MessageId { get; set; }
        public Guid TicketId { get; set; }
    }

    private sealed class MessengerContactDto
    {
        public Guid UserId { get; set; }
        public bool Linked { get; set; }
        public string? PrimaryMessenger { get; set; }
        public long? TelegramChatId { get; set; }
        public string? DiscordUserId { get; set; }
    }

    private sealed class TelegramContactDto
    {
        public Guid? UserId { get; set; }
        public long? TelegramChatId { get; set; }
        public string? TelegramUsername { get; set; }
        public string? DisplayName { get; set; }
    }

    private sealed class TelegramConfirmResponse
    {
        public bool Ok { get; set; }
        public string? Message { get; set; }
    }

    private sealed record TelegramConfirmRequest(string Code, long ChatId, string? Username);

    private sealed record TelegramMarkMessageRequest(long ChatId, int MessageId);

    private sealed record TelegramUserMessageRequest(Guid UserId, string Message, bool ForceNewTicket);

    private sealed record TelegramAdminReplyRequest(Guid TicketId, string? AuthorName, string? Message, long? TelegramChatId, int? TelegramMessageId, Guid? ReplyToMessageId, Guid? AdminUserId);
}
