using Microsoft.EntityFrameworkCore;
using TaskForge.Identity.Api.Data;
using TaskForge.Identity.Api.Domain;
using static TaskForge.Identity.Api.Services.Access.IdentityApiAccessService;
using static TaskForge.Identity.Api.Services.Serialization.IdentityApiSerializationService;

namespace TaskForge.Identity.Api.Services.Security;

// A fresh single-statement snapshot. No cached authorization, no default-row
// insertion on a GET and no credentials in the serialized browser session.
internal sealed record BrowserSessionSnapshot(IdentityUser User, BlockedAccount? Block,
    string[] Roles, string UiSettingsJson)
{
    internal bool IsBlocked(DateTimeOffset now) => Block is not null &&
        (!Block.ExpiresAtUtc.HasValue || Block.ExpiresAtUtc > now);

    internal static async Task<BrowserSessionSnapshot?> LoadAsync(IdentityDbContext db, Guid id, CancellationToken ct)
    {
        var rows = await (from user in db.Users.AsNoTracking()
            where user.Id == id
            join b in db.BlockedAccounts.AsNoTracking() on user.Id equals b.UserId into blocks
            from block in blocks.DefaultIfEmpty()
            join s in db.UiSettings.AsNoTracking() on user.Id equals s.UserId into settings
            from setting in settings.DefaultIfEmpty()
            join r in db.UserFeatureRoles.AsNoTracking() on user.Id equals r.UserId into featureRoles
            from role in featureRoles.DefaultIfEmpty()
            select new { User = user, Block = block, Settings = setting, Code = role == null ? null : role.Code })
            .ToListAsync(ct);
        if (rows.Count == 0) return null;
        var first = rows[0];
        return new(first.User, first.Block,
            MergeRoles(first.User.Role, rows.Where(x => x.Code is not null).Select(x => x.Code!)),
            first.Settings?.DataJson ?? DefaultUiSettingsJson());
    }
}
