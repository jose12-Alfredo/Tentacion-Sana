using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace TentacionSana.Infrastructure.Persistence.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261215000000_AddDeliveryTastingNotes")]
public sealed class AddDeliveryTastingNotes : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.AddColumn<string>(
        name: "TastingNotes", schema: "tentacion_sana", table: "DeliveryLines", type: "character varying(1000)", maxLength: 1000, nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropColumn(
        name: "TastingNotes", schema: "tentacion_sana", table: "DeliveryLines");
}
