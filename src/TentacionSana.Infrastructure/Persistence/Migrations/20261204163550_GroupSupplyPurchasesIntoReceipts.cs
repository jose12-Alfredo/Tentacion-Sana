using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TentacionSana.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class GroupSupplyPurchasesIntoReceipts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(
                name: "SupplyPurchaseId",
                schema: "tentacion_sana",
                table: "CashPayables",
                newName: "SupplyPurchaseReceiptId");

            migrationBuilder.RenameIndex(
                name: "IX_CashPayables_SupplyPurchaseId",
                schema: "tentacion_sana",
                table: "CashPayables",
                newName: "IX_CashPayables_SupplyPurchaseReceiptId");

            migrationBuilder.RenameColumn(
                name: "SupplyPurchaseId",
                schema: "tentacion_sana",
                table: "CashMovements",
                newName: "SupplyPurchaseReceiptId");

            migrationBuilder.RenameIndex(
                name: "IX_CashMovements_SupplyPurchaseId",
                schema: "tentacion_sana",
                table: "CashMovements",
                newName: "IX_CashMovements_SupplyPurchaseReceiptId");

            migrationBuilder.AddColumn<Guid>(
                name: "ReceiptId",
                schema: "tentacion_sana",
                table: "SupplyPurchases",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.CreateTable(
                name: "SupplyPurchaseReceipts",
                schema: "tentacion_sana",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PurchasedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    SupplierName = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    RegisteredByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SupplyPurchaseReceipts", x => x.Id);
                });

            // Cada compra existente pasa a ser una compra de una sola línea. El comprobante reutiliza
            // el Id de la línea para que los egresos y rendiciones ya registrados (que guardaban ese Id)
            // sigan apuntando a su compra sin reescribir caja.
            migrationBuilder.Sql("""
                INSERT INTO tentacion_sana."SupplyPurchaseReceipts" ("Id", "PurchasedAtUtc", "SupplierName", "RegisteredByUserId", "CreatedAtUtc")
                SELECT p."Id", p."PurchasedAtUtc", NULL, p."RegisteredByUserId",
                       COALESCE((SELECT MIN(m."OccurredAtUtc") FROM tentacion_sana."SupplyMovements" m
                                 WHERE m."PurchaseId" = p."Id" AND m."Kind" = 'Purchase'), p."PurchasedAtUtc")
                FROM tentacion_sana."SupplyPurchases" p;

                UPDATE tentacion_sana."SupplyPurchases" SET "ReceiptId" = "Id";
                """);

            migrationBuilder.CreateIndex(
                name: "IX_SupplyPurchases_ReceiptId",
                schema: "tentacion_sana",
                table: "SupplyPurchases",
                column: "ReceiptId");

            migrationBuilder.CreateIndex(
                name: "IX_SupplyPurchaseReceipts_PurchasedAtUtc",
                schema: "tentacion_sana",
                table: "SupplyPurchaseReceipts",
                column: "PurchasedAtUtc");

            migrationBuilder.AddForeignKey(
                name: "FK_SupplyPurchases_SupplyPurchaseReceipts_ReceiptId",
                schema: "tentacion_sana",
                table: "SupplyPurchases",
                column: "ReceiptId",
                principalSchema: "tentacion_sana",
                principalTable: "SupplyPurchaseReceipts",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Las compras de varias líneas registradas después de esta migración no pueden volver al
            // modelo anterior sin perder la relación con su pago: revertir solo es seguro antes de usarlas.
            migrationBuilder.DropForeignKey(
                name: "FK_SupplyPurchases_SupplyPurchaseReceipts_ReceiptId",
                schema: "tentacion_sana",
                table: "SupplyPurchases");

            migrationBuilder.DropTable(
                name: "SupplyPurchaseReceipts",
                schema: "tentacion_sana");

            migrationBuilder.DropIndex(
                name: "IX_SupplyPurchases_ReceiptId",
                schema: "tentacion_sana",
                table: "SupplyPurchases");

            migrationBuilder.DropColumn(
                name: "ReceiptId",
                schema: "tentacion_sana",
                table: "SupplyPurchases");

            migrationBuilder.RenameColumn(
                name: "SupplyPurchaseReceiptId",
                schema: "tentacion_sana",
                table: "CashPayables",
                newName: "SupplyPurchaseId");

            migrationBuilder.RenameIndex(
                name: "IX_CashPayables_SupplyPurchaseReceiptId",
                schema: "tentacion_sana",
                table: "CashPayables",
                newName: "IX_CashPayables_SupplyPurchaseId");

            migrationBuilder.RenameColumn(
                name: "SupplyPurchaseReceiptId",
                schema: "tentacion_sana",
                table: "CashMovements",
                newName: "SupplyPurchaseId");

            migrationBuilder.RenameIndex(
                name: "IX_CashMovements_SupplyPurchaseReceiptId",
                schema: "tentacion_sana",
                table: "CashMovements",
                newName: "IX_CashMovements_SupplyPurchaseId");
        }
    }
}
