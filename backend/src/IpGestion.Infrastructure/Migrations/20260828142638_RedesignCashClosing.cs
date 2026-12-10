using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IpGestion.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RedesignCashClosing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // El cierre nunca estuvo conectado a ninguna UI — cualquier fila preexistente
            // (creada llamando al endpoint viejo directamente) usa un schema incompatible
            // con las nuevas columnas NOT NULL/FK de abajo.
            migrationBuilder.Sql("DELETE FROM \"CashClosings\";");

            migrationBuilder.DropColumn(
                name: "FechaCierre",
                table: "CashClosings");

            migrationBuilder.RenameColumn(
                name: "LiquidezFinalUsd",
                table: "CashClosings",
                newName: "IngresosUsd");

            migrationBuilder.RenameColumn(
                name: "IngresosHoy",
                table: "CashClosings",
                newName: "ExpectedUsdt");

            migrationBuilder.RenameColumn(
                name: "EgresosHoy",
                table: "CashClosings",
                newName: "ExpectedUsdCash");

            migrationBuilder.AddColumn<Guid>(
                name: "CajaId",
                table: "CashClosings",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<decimal>(
                name: "CountedArsCash",
                table: "CashClosings",
                type: "numeric(18,4)",
                precision: 18,
                scale: 4,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "CountedUsdCash",
                table: "CashClosings",
                type: "numeric(18,4)",
                precision: 18,
                scale: 4,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "EgresosUsd",
                table: "CashClosings",
                type: "numeric(18,4)",
                precision: 18,
                scale: 4,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "ExpectedArsCash",
                table: "CashClosings",
                type: "numeric(18,4)",
                precision: 18,
                scale: 4,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "ExpectedArsTr",
                table: "CashClosings",
                type: "numeric(18,4)",
                precision: 18,
                scale: 4,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "ExpectedMercadoPago",
                table: "CashClosings",
                type: "numeric(18,4)",
                precision: 18,
                scale: 4,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<string>(
                name: "Notes",
                table: "CashClosings",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PeriodFrom",
                table: "CashClosings",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<DateTime>(
                name: "PeriodTo",
                table: "CashClosings",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<Guid>(
                name: "UserId",
                table: "CashClosings",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<string>(
                name: "UserName",
                table: "CashClosings",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateIndex(
                name: "IX_CashClosings_CajaId",
                table: "CashClosings",
                column: "CajaId");

            migrationBuilder.CreateIndex(
                name: "IX_CashClosings_TenantId_CajaId_PeriodTo",
                table: "CashClosings",
                columns: new[] { "TenantId", "CajaId", "PeriodTo" });

            migrationBuilder.AddForeignKey(
                name: "FK_CashClosings_Cajas_CajaId",
                table: "CashClosings",
                column: "CajaId",
                principalTable: "Cajas",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_CashClosings_Cajas_CajaId",
                table: "CashClosings");

            migrationBuilder.DropIndex(
                name: "IX_CashClosings_CajaId",
                table: "CashClosings");

            migrationBuilder.DropIndex(
                name: "IX_CashClosings_TenantId_CajaId_PeriodTo",
                table: "CashClosings");

            migrationBuilder.DropColumn(
                name: "CajaId",
                table: "CashClosings");

            migrationBuilder.DropColumn(
                name: "CountedArsCash",
                table: "CashClosings");

            migrationBuilder.DropColumn(
                name: "CountedUsdCash",
                table: "CashClosings");

            migrationBuilder.DropColumn(
                name: "EgresosUsd",
                table: "CashClosings");

            migrationBuilder.DropColumn(
                name: "ExpectedArsCash",
                table: "CashClosings");

            migrationBuilder.DropColumn(
                name: "ExpectedArsTr",
                table: "CashClosings");

            migrationBuilder.DropColumn(
                name: "ExpectedMercadoPago",
                table: "CashClosings");

            migrationBuilder.DropColumn(
                name: "Notes",
                table: "CashClosings");

            migrationBuilder.DropColumn(
                name: "PeriodFrom",
                table: "CashClosings");

            migrationBuilder.DropColumn(
                name: "PeriodTo",
                table: "CashClosings");

            migrationBuilder.DropColumn(
                name: "UserId",
                table: "CashClosings");

            migrationBuilder.DropColumn(
                name: "UserName",
                table: "CashClosings");

            migrationBuilder.RenameColumn(
                name: "IngresosUsd",
                table: "CashClosings",
                newName: "LiquidezFinalUsd");

            migrationBuilder.RenameColumn(
                name: "ExpectedUsdt",
                table: "CashClosings",
                newName: "IngresosHoy");

            migrationBuilder.RenameColumn(
                name: "ExpectedUsdCash",
                table: "CashClosings",
                newName: "EgresosHoy");

            migrationBuilder.AddColumn<DateOnly>(
                name: "FechaCierre",
                table: "CashClosings",
                type: "date",
                nullable: false,
                defaultValue: new DateOnly(1, 1, 1));
        }
    }
}
