using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IMed.Api.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DiscountCatalog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "discount_pct_max",
                table: "billing_price_list_item");

            migrationBuilder.AddColumn<bool>(
                name: "discount_pending",
                table: "billing_charge",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<decimal>(
                name: "min_unit_price",
                table: "billing_charge",
                type: "numeric(19,4)",
                precision: 19,
                scale: 4,
                nullable: true);

            // El piso se congela en el cargo desde ahora. Los cargos pendientes de facturar que ya
            // existían lo toman del precio de su tarifario que regía cuando se capturaron, para
            // que el piso les siga valiendo al descontarlos.
            migrationBuilder.Sql("""
                UPDATE billing_charge c
                   SET min_unit_price = p.min_price
                  FROM billing_price_list_item p
                 WHERE c.status = 'Captured'
                   AND c.price_list_id = p.price_list_id
                   AND c.billable_item_id = p.billable_item_id
                   AND p.min_price IS NOT NULL
                   AND p.valid_from <= c.created_at::date
                   AND (p.valid_to IS NULL OR p.valid_to >= c.created_at::date);
                """);

            migrationBuilder.CreateTable(
                name: "billing_charge_discount",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    charge_id = table.Column<Guid>(type: "uuid", nullable: false),
                    discount_id = table.Column<Guid>(type: "uuid", nullable: false),
                    location_id = table.Column<Guid>(type: "uuid", nullable: false),
                    discount_code = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    discount_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    value = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: false),
                    amount = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: false),
                    level = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    group_id = table.Column<Guid>(type: "uuid", nullable: true),
                    reference = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    stackable = table.Column<bool>(type: "boolean", nullable: false),
                    required_authorization = table.Column<bool>(type: "boolean", nullable: false),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    applied_by = table.Column<Guid>(type: "uuid", nullable: false),
                    applied_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    authorized_by = table.Column<Guid>(type: "uuid", nullable: true),
                    authorized_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    rejected_by = table.Column<Guid>(type: "uuid", nullable: true),
                    rejected_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    rejection_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    removed_by = table.Column<Guid>(type: "uuid", nullable: true),
                    removed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_billing_charge_discount", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "billing_discount",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    value_mode = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    value = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: true),
                    requires_authorization = table.Column<bool>(type: "boolean", nullable: false),
                    level = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    stackable = table.Column<bool>(type: "boolean", nullable: false),
                    reference_label = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    valid_from = table.Column<DateOnly>(type: "date", nullable: true),
                    valid_to = table.Column<DateOnly>(type: "date", nullable: true),
                    location_ids = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                    item_kinds = table.Column<string[]>(type: "text[]", nullable: false),
                    billable_item_ids = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                    active = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_billing_discount", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_billing_charge_discount_org_account",
                table: "billing_charge_discount",
                columns: new[] { "organization_id", "account_id" });

            migrationBuilder.CreateIndex(
                name: "ix_billing_charge_discount_org_charge",
                table: "billing_charge_discount",
                columns: new[] { "organization_id", "charge_id" });

            migrationBuilder.CreateIndex(
                name: "ix_billing_charge_discount_org_group",
                table: "billing_charge_discount",
                columns: new[] { "organization_id", "group_id" });

            migrationBuilder.CreateIndex(
                name: "ix_billing_charge_discount_org_status",
                table: "billing_charge_discount",
                columns: new[] { "organization_id", "status" });

            migrationBuilder.CreateIndex(
                name: "ux_billing_discount_org_code",
                table: "billing_discount",
                columns: new[] { "organization_id", "code" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "billing_charge_discount");

            migrationBuilder.DropTable(
                name: "billing_discount");

            migrationBuilder.DropColumn(
                name: "discount_pending",
                table: "billing_charge");

            migrationBuilder.DropColumn(
                name: "min_unit_price",
                table: "billing_charge");

            migrationBuilder.AddColumn<decimal>(
                name: "discount_pct_max",
                table: "billing_price_list_item",
                type: "numeric(7,4)",
                precision: 7,
                scale: 4,
                nullable: true);
        }
    }
}
