using BusinessOS.Domain.Entities;

namespace BusinessOS.Infrastructure.Migrations;

// Data-only part of AddConfigurablePipelines: gives every company a default "Sales" pipeline with the
// six historical stages and moves every existing deal onto the stage matching its Deal.Stage.
//
//   * Pure SQL, portable text per statement (one uuid dialect fragment), the same statements run in the
//     migration (Postgres) and in the unit tests (SQLite).
//   * IDEMPOTENT: inserts are guarded by NOT EXISTS, the deal update by "stageId IS NULL".
//   * No data loss: Deal.Stage is left untouched, deals are only given a pipelineId and stageId.
//   * Tenant-safe: every join is constrained by companyId.
public static class PipelineBackfillSql
{
    public static IReadOnlyList<string> Statements(BackfillDialect dialect)
    {
        var uuid = dialect == BackfillDialect.Postgres ? "gen_random_uuid()::text" : "lower(hex(randomblob(16)))";
        var statements = new List<string>
        {
            $"""
            INSERT INTO pipelines ("id", "companyId", "name", "isDefault", "order", "createdAt", "updatedAt")
            SELECT {uuid}, c."id", '{DefaultPipeline.Name}', {(dialect == BackfillDialect.Postgres ? "TRUE" : "1")}, 0, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP
            FROM companies c
            WHERE NOT EXISTS (SELECT 1 FROM pipelines p WHERE p."companyId" = c."id")
            """,
        };

        for (var i = 0; i < DefaultPipeline.Stages.Length; i++)
        {
            var s = DefaultPipeline.Stages[i];
            statements.Add($"""
                INSERT INTO pipeline_stages ("id", "companyId", "pipelineId", "name", "order", "defaultProbability", "color", "type", "legacyStage", "createdAt")
                SELECT {uuid}, p."companyId", p."id", '{s.Name}', {i}, {s.Probability}, '{s.Color}', {(int)s.Type}, {(int)s.Legacy}, CURRENT_TIMESTAMP
                FROM pipelines p
                WHERE p."isDefault" = {(dialect == BackfillDialect.Postgres ? "TRUE" : "1")}
                  AND NOT EXISTS (SELECT 1 FROM pipeline_stages st WHERE st."pipelineId" = p."id" AND st."legacyStage" = {(int)s.Legacy})
                """);
        }

        statements.Add($"""
            UPDATE deals
            SET "pipelineId" = (SELECT p."id" FROM pipelines p WHERE p."companyId" = deals."companyId" AND p."isDefault" = {(dialect == BackfillDialect.Postgres ? "TRUE" : "1")}),
                "stageId" = (SELECT st."id" FROM pipeline_stages st
                             JOIN pipelines p ON p."id" = st."pipelineId"
                             WHERE p."companyId" = deals."companyId" AND p."isDefault" = {(dialect == BackfillDialect.Postgres ? "TRUE" : "1")}
                               AND st."legacyStage" = deals."stage")
            WHERE "stageId" IS NULL
            """);

        return statements;
    }

}
