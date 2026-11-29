using Microsoft.Data.Sqlite;

namespace Triada.Data;

/// <summary>
/// Тарифы и цены. Тарифы привязываются к группам через group_tariffs; если у группы
/// нет ни одной привязки, действуют тарифы её направления и общие тарифы.
/// </summary>
public static class Pricing
{
    /// <summary>
    /// Условие «тариф t доступен группе g». Если у группы есть явные привязки —
    /// действуют только они, иначе тарифы направления и общие (direction_id IS NULL).
    /// </summary>
    public static string AvailableForGroupSql(string groupAlias, string tariffAlias) => $"""
        (EXISTS (SELECT 1 FROM group_tariffs gt
                 WHERE gt.group_id={groupAlias}.id AND gt.tariff_id={tariffAlias}.id)
         OR (NOT EXISTS (SELECT 1 FROM group_tariffs gtx WHERE gtx.group_id={groupAlias}.id)
             AND ({tariffAlias}.direction_id IS NULL
                  OR {tariffAlias}.direction_id={groupAlias}.direction_id)
             AND {DurationMatchSql(groupAlias, tariffAlias)}))
        """;

    /// <summary>
    /// Условие «длительность занятия группы подходит тарифу». Если у группы нет
    /// активных слотов расписания, длительность неизвестна и тариф не ограничивается.
    /// </summary>
    public static string DurationMatchSql(string groupAlias, string tariffAlias) => $"""
        ({tariffAlias}.duration_min <= 0
         OR NOT EXISTS (SELECT 1 FROM schedule_slots s
                        WHERE s.group_id={groupAlias}.id AND s.active=1)
         OR EXISTS (SELECT 1 FROM schedule_slots s
                    WHERE s.group_id={groupAlias}.id AND s.active=1
                      AND s.duration_min={tariffAlias}.duration_min))
        """;

    /// <summary>Пересобирает автоматические привязки тарифов к группам по направлению и длительности занятия.</summary>
    public static void SyncAutoBindings(SqliteConnection c, long? groupId = null)
    {
        if (groupId is null)
            c.Exec("DELETE FROM group_tariffs WHERE auto=1");
        else
            c.Exec("DELETE FROM group_tariffs WHERE auto=1 AND group_id=@g", ("@g", groupId.Value));
        InsertAutoBindings(c, null, groupId);
    }

    /// <summary>Пересобирает автоматические привязки одного тарифа.</summary>
    public static void SyncAutoBindingsForTariff(SqliteConnection c, long tariffId)
    {
        c.Exec("DELETE FROM group_tariffs WHERE auto=1 AND tariff_id=@t", ("@t", tariffId));
        InsertAutoBindings(c, tariffId, null);
    }

    private static void InsertAutoBindings(SqliteConnection c, long? tariffId, long? groupId)
    {
        var filter = $"{(tariffId is null ? "" : "AND t.id=@t")} {(groupId is null ? "" : "AND g.id=@g")}";
        var args = new List<(string, object?)>();
        if (tariffId is not null) args.Add(("@t", tariffId.Value));
        if (groupId is not null) args.Add(("@g", groupId.Value));
        c.Exec($"""
            INSERT OR IGNORE INTO group_tariffs(group_id, tariff_id, auto)
            SELECT g.id, t.id, 1
            FROM groups g JOIN tariffs t
              ON t.active=1 AND t.auto_groups=1 AND t.duration_min>0
             AND (t.direction_id IS NULL OR t.direction_id = g.direction_id)
            WHERE g.active=1 {filter}
              AND EXISTS (SELECT 1 FROM schedule_slots s
                          WHERE s.group_id=g.id AND s.active=1 AND s.duration_min=t.duration_min)
            """, args.ToArray());
    }

    public static bool TariffAvailableForGroup(SqliteConnection c, long groupId, long tariffId)
        => c.Long($"""
            SELECT COUNT(*) FROM groups g JOIN tariffs t ON t.id=@t AND t.active=1
            WHERE g.id=@g AND {AvailableForGroupSql("g", "t")}
            """, ("@g", groupId), ("@t", tariffId)) > 0;

    /// <summary>
    /// Цена разового посещения для занятия. Выражение рассчитано на алиас lessons = l.
    /// Приоритет: цена самого занятия → тариф «Разовое», привязанный к группе →
    /// тариф «Разовое» направления группы → общий тариф → минимальный действующий.
    /// </summary>
    public static string SinglePriceSql => $"""
        COALESCE(NULLIF(l.price_single, 0),
          (SELECT MIN(t.price) FROM tariffs t
             JOIN group_tariffs gt ON gt.tariff_id = t.id AND gt.group_id = l.group_id
            WHERE t.kind='single' AND t.active=1),
          (SELECT MIN(t.price) FROM tariffs t JOIN groups g ON g.id = l.group_id
            WHERE t.kind='single' AND t.active=1 AND t.direction_id = g.direction_id
              AND NOT EXISTS (SELECT 1 FROM group_tariffs gt WHERE gt.group_id = g.id)
              AND {DurationMatchSql("g", "t")}),
          (SELECT MIN(t.price) FROM tariffs t JOIN groups g ON g.id = l.group_id
            WHERE t.kind='single' AND t.active=1 AND t.direction_id IS NULL
              AND NOT EXISTS (SELECT 1 FROM group_tariffs gt WHERE gt.group_id = g.id)
              AND {DurationMatchSql("g", "t")}),
          (SELECT MIN(price) FROM tariffs WHERE kind='single' AND active=1),
          0)
        """;
}
