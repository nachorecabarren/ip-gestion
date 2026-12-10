using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IpGestion.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class TradeInStockLinkAndModel : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Pre-existing rows (old schema: free-text ModelName, no real ModelId)
            // can't be mapped to a CatalogModel — clear them before the new FK
            // constraint below, which would otherwise fail on any such row.
            migrationBuilder.Sql("DELETE FROM \"TradeIns\";");

            migrationBuilder.DropColumn(
                name: "ModelName",
                table: "TradeIns");

            migrationBuilder.RenameColumn(
                name: "TradeInSaleId",
                table: "StockItems",
                newName: "TradeInId");

            migrationBuilder.AddColumn<string>(
                name: "Color",
                table: "TradeIns",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Condition",
                table: "TradeIns",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "ImeiSerial",
                table: "TradeIns",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ModelId",
                table: "TradeIns",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<decimal>(
                name: "SuggestedPriceUsd",
                table: "TradeIns",
                type: "numeric(18,4)",
                precision: 18,
                scale: 4,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.CreateIndex(
                name: "IX_TradeIns_ModelId",
                table: "TradeIns",
                column: "ModelId");

            migrationBuilder.CreateIndex(
                name: "IX_StockItems_TradeInId",
                table: "StockItems",
                column: "TradeInId",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_StockItems_TradeIns_TradeInId",
                table: "StockItems",
                column: "TradeInId",
                principalTable: "TradeIns",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_TradeIns_CatalogModels_ModelId",
                table: "TradeIns",
                column: "ModelId",
                principalTable: "CatalogModels",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_StockItems_TradeIns_TradeInId",
                table: "StockItems");

            migrationBuilder.DropForeignKey(
                name: "FK_TradeIns_CatalogModels_ModelId",
                table: "TradeIns");

            migrationBuilder.DropIndex(
                name: "IX_TradeIns_ModelId",
                table: "TradeIns");

            migrationBuilder.DropIndex(
                name: "IX_StockItems_TradeInId",
                table: "StockItems");

            migrationBuilder.DropColumn(
                name: "Color",
                table: "TradeIns");

            migrationBuilder.DropColumn(
                name: "Condition",
                table: "TradeIns");

            migrationBuilder.DropColumn(
                name: "ImeiSerial",
                table: "TradeIns");

            migrationBuilder.DropColumn(
                name: "ModelId",
                table: "TradeIns");

            migrationBuilder.DropColumn(
                name: "SuggestedPriceUsd",
                table: "TradeIns");

            migrationBuilder.RenameColumn(
                name: "TradeInId",
                table: "StockItems",
                newName: "TradeInSaleId");

            migrationBuilder.AddColumn<string>(
                name: "ModelName",
                table: "TradeIns",
                type: "text",
                nullable: false,
                defaultValue: "");
        }
    }
}
