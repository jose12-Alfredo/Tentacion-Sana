using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TentacionSana.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Corrige entregas abiertas que quedaron con la fecha anterior después de cambiar la fecha
    /// prometida del pedido (antes el cambio no se propagaba a la entrega ni a la nota).
    /// Solo toca entregas no completadas ni canceladas y deja constancia en su historial.
    /// Una entrega se considera desactualizada cuando:
    /// - su fecha es anterior a la prometida (al asignar nunca se programa antes de la promesa), o
    /// - la promesa es futura y la entrega quedó programada para un día posterior.
    /// No se tocan los pedidos vencidos programados para hoy: al asignar se usa "ahora" a propósito.
    /// </summary>
    public partial class SyncOpenDeliveryDatesWithPromisedDates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                WITH stale AS (
                    SELECT d."Id", d."Status", d."ScheduledAtUtc" AS "PreviousAtUtc", o."PromisedAtUtc",
                           COALESCE(o."UpdatedByUserId", o."CreatedByUserId") AS "UserId"
                    FROM tentacion_sana."Deliveries" d
                    JOIN tentacion_sana."Orders" o ON o."Id" = d."OrderId"
                    WHERE d."Status" NOT IN ('Delivered', 'Cancelled')
                      AND o."ArchivedAtUtc" IS NULL
                      AND o."PromisedAtUtc" IS NOT NULL
                      AND (
                          (d."ScheduledAtUtc" AT TIME ZONE 'America/La_Paz')::date < (o."PromisedAtUtc" AT TIME ZONE 'America/La_Paz')::date
                          OR (o."PromisedAtUtc" > now()
                              AND (d."ScheduledAtUtc" AT TIME ZONE 'America/La_Paz')::date > (o."PromisedAtUtc" AT TIME ZONE 'America/La_Paz')::date)
                      )
                ), updated AS (
                    UPDATE tentacion_sana."Deliveries" d
                    SET "ScheduledAtUtc" = s."PromisedAtUtc", "Version" = d."Version" + 1
                    FROM stale s
                    WHERE d."Id" = s."Id"
                    RETURNING d."Id"
                )
                INSERT INTO tentacion_sana."DeliveryStatusHistory" ("Id", "ChangedAtUtc", "DeliveryId", "NewStatus", "PreviousStatus", "Reason", "UserId")
                SELECT gen_random_uuid(), now(), s."Id", s."Status", s."Status",
                       'Fecha programada sincronizada con la fecha prometida del pedido: '
                       || to_char(s."PreviousAtUtc" AT TIME ZONE 'America/La_Paz', 'DD/MM/YYYY HH24:MI') || ' → '
                       || to_char(s."PromisedAtUtc" AT TIME ZONE 'America/La_Paz', 'DD/MM/YYYY HH24:MI') || ' (corrección automática).',
                       s."UserId"
                FROM stale s
                JOIN updated u ON u."Id" = s."Id";
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Corrección de datos: no se revierte (la fecha anterior queda registrada en el historial).
        }
    }
}
