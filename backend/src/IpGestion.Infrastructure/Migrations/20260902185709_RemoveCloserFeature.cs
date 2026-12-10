using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IpGestion.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RemoveCloserFeature : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SaleCloserCommissions");

            migrationBuilder.DropColumn(
                name: "IsCloser",
                table: "TenantUsers");

            migrationBuilder.DropColumn(
                name: "CloserCommissionEnabled",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "CloserCommissionType",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "CloserCommissionValue",
                table: "Tenants");

            migrationBuilder.RenameColumn(
                name: "CloserIds",
                table: "Sales",
                newName: "SoldByUserIds");

            migrationBuilder.AddColumn<int>(
                name: "DepositMethod",
                table: "Reservations",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DepositMethod",
                table: "Reservations");

            migrationBuilder.RenameColumn(
                name: "SoldByUserIds",
                table: "Sales",
                newName: "CloserIds");

            migrationBuilder.AddColumn<bool>(
                name: "IsCloser",
                table: "TenantUsers",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "CloserCommissionEnabled",
                table: "Tenants",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "CloserCommissionType",
                table: "Tenants",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<decimal>(
                name: "CloserCommissionValue",
                table: "Tenants",
                type: "numeric(18,4)",
                precision: 18,
                scale: 4,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.CreateTable(
                name: "SaleCloserCommissions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SaleId = table.Column<Guid>(type: "uuid", nullable: false),
                    AmountUsd = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: false),
                    CloserUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PeriodMonth = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SaleCloserCommissions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SaleCloserCommissions_Sales_SaleId",
                        column: x => x.SaleId,
                        principalTable: "Sales",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SaleCloserCommissions_SaleId",
                table: "SaleCloserCommissions",
                column: "SaleId");
        }
    }
}
