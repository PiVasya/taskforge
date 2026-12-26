package com.taskforge.folia;

import com.google.gson.Gson;
import net.kyori.adventure.text.Component;
import net.kyori.adventure.text.format.NamedTextColor;
import net.kyori.adventure.text.format.TextDecoration;
import net.kyori.adventure.text.serializer.legacy.LegacyComponentSerializer;
import net.kyori.adventure.text.serializer.plain.PlainTextComponentSerializer;
import org.bukkit.entity.Entity;
import org.bukkit.entity.Player;
import org.bukkit.event.entity.PlayerDeathEvent;
import org.bukkit.plugin.java.JavaPlugin;

import java.io.IOException;
import java.io.InputStreamReader;
import java.nio.charset.StandardCharsets;
import java.util.Map;
import java.util.Objects;
import java.util.regex.Pattern;

import static net.kyori.adventure.text.format.NamedTextColor.*;

final class ChatPresentation {
    private static final Pattern UNSAFE = Pattern.compile("§.|[\\p{Cc}\\p{Zl}\\p{Zp}\\u202A-\\u202E\\u2066-\\u2069]");
    private final Map<String, Award> awards;

    ChatPresentation(JavaPlugin plugin) {
        try (var reader = new InputStreamReader(Objects.requireNonNull(plugin.getResource("advancements.json")),
                StandardCharsets.UTF_8)) {
            awards = Map.copyOf(new Gson().fromJson(reader, Catalog.class));
        } catch (IOException | RuntimeException error) {
            throw new IllegalStateException("Cannot load advancement catalog", error);
        }
    }

    private static final class Catalog extends java.util.HashMap<String, Award> {}

    Award award(String key) {
        return awards.get(key);
    }

    record Award(String title, String description, String frame) {
        private String verb() {
            return switch (frame) {
                case "challenge" -> "прошёлъ испытаніе";
                case "goal" -> "достигъ цѣли";
                default -> "получилъ достиженіе";
            };
        }

        String sentence(String player) {
            return player + " " + verb() + " «" + title + "»";
        }

        Component announcement(String player) {
            NamedTextColor color = switch (frame) {
                case "challenge" -> LIGHT_PURPLE;
                case "goal" -> GOLD;
                default -> GREEN;
            };
            var tooltip = Component.text(title, color, TextDecoration.BOLD)
                    .appendNewline().append(Component.text(description, WHITE).decoration(TextDecoration.BOLD, false));
            return Component.text("✦ ", color)
                    .append(Component.text(player, WHITE))
                    .append(Component.text(" " + verb() + " ", GRAY))
                    .append(Component.text("«" + title + "»", color, TextDecoration.BOLD).hoverEvent(tooltip));
        }
    }

    static String plain(Component value) {
        return clean(PlainTextComponentSerializer.plainText().serialize(value));
    }

    private static String clean(String value) {
        return UNSAFE.matcher(value).replaceAll(" ").replace("§", "").strip();
    }

    static Component fromSite(String prefix, String author, String message) {
        return Component.empty()
                .append(LegacyComponentSerializer.legacySection().deserialize(prefix.stripTrailing()))
                .append(Component.text(" " + clean(author), LIGHT_PURPLE))
                .append(Component.text(" › ", DARK_GRAY))
                .append(Component.text(clean(message), WHITE));
    }

    static String death(PlayerDeathEvent event) {
        var source = event.getDamageSource();
        var victim = event.getEntity();
        String cause = source.getDamageType().getKey().getKey();
        String reason = switch (cause) {
            case "fall", "ender_pearl" -> "разбился при падении";
            case "lava" -> "угодил в лаву";
            case "drown" -> "утонул";
            case "in_fire", "on_fire", "campfire" -> "сгорел";
            case "hot_floor" -> "обжёгся о магму";
            case "out_of_world" -> "сорвался в пустоту";
            case "outside_border" -> "погиб за границей мира";
            case "lightning_bolt" -> "погиб от удара молнии";
            case "explosion", "player_explosion", "bad_respawn_point" -> "погиб при взрыве";
            case "freeze" -> "замёрз насмерть";
            case "starve" -> "погиб от голода";
            case "fly_into_wall" -> "врезался в стену";
            case "in_wall", "cramming" -> "задохнулся";
            case "falling_anvil" -> "попал под наковальню";
            case "falling_block" -> "погиб под обвалом";
            case "falling_stalactite", "stalagmite" -> "погиб на остриях капельника";
            case "cactus" -> "напоролся на кактус";
            case "sweet_berry_bush" -> "запутался в колючих кустах";
            case "magic", "indirect_magic" -> "погиб от магии";
            case "wither", "wither_skull" -> "иссушён";
            case "dragon_breath" -> "погиб в дыхании дракона";
            case "sonic_boom" -> "погиб от звукового удара";
            case "fireball", "unattributed_fireball" -> "погиб от огненного шара";
            case "fireworks" -> "погиб от фейерверка";
            case "arrow" -> "сражён стрелой";
            case "trident" -> "пронзён трезубцем";
            case "spear" -> "пронзён копьём";
            case "mace_smash" -> "пал под ударом булавы";
            case "thorns" -> "погиб от шипов";
            case "sting" -> "погиб от укуса";
            case "mob_attack", "mob_attack_no_aggro", "player_attack", "mob_projectile" -> "пал в бою";
            default -> "погиб";
        };
        Entity attacker = source.getCausingEntity();
        String opponent = attacker == null || attacker.getUniqueId().equals(victim.getUniqueId())
                ? "" : opponentName(attacker);
        return victim.getName() + " " + reason + (opponent.isEmpty() ? "" : " · " + opponent);
    }

    private static String opponentName(Entity entity) {
        if (entity instanceof Player player) return player.getName();
        return switch (entity.getType()) {
            case ZOMBIE -> "Зомби";
            case ZOMBIE_VILLAGER -> "Зомби-житель";
            case SKELETON -> "Скелет";
            case SPIDER -> "Паук";
            case CAVE_SPIDER -> "Пещерный паук";
            case CREEPER -> "Крипер";
            case ENDERMAN -> "Странник Края";
            case ENDER_DRAGON -> "Дракон Края";
            case GUARDIAN -> "Страж";
            case ELDER_GUARDIAN -> "Древний страж";
            case WARDEN -> "Хранитель";
            case GHAST -> "Гаст";
            case PHANTOM -> "Фантом";
            case DROWNED -> "Утопленник";
            case BLAZE -> "Ифрит";
            case WITHER -> "Иссушитель";
            case WITHER_SKELETON -> "Скелет-иссушитель";
            case PIGLIN -> "Пиглин";
            case PIGLIN_BRUTE -> "Брутальный пиглин";
            case ZOMBIFIED_PIGLIN -> "Зомбифицированный пиглин";
            case HOGLIN -> "Хоглин";
            case WITCH -> "Ведьма";
            case WOLF -> "Волк";
            case IRON_GOLEM -> "Железный голем";
            case PILLAGER -> "Разбойник";
            case VINDICATOR -> "Поборник";
            case VEX -> "Вредина";
            case MAGMA_CUBE -> "Магмовый куб";
            case SLIME -> "Слизень";
            case SHULKER -> "Шалкер";
            case BREEZE -> "Вихрь";
            case BOGGED -> "Болотник";
            case RAVAGER -> "Разоритель";
            default -> "";
        };
    }
}
