using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BusinessOS.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class DealProductsAndInvoiceLines : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "deal_product_rows",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    dealId = table.Column<string>(type: "text", nullable: false),
                    productId = table.Column<string>(type: "text", nullable: true),
                    name = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    quantity = table.Column<decimal>(type: "numeric", nullable: false),
                    unit = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    unitPrice = table.Column<decimal>(type: "numeric", nullable: false),
                    discountPercent = table.Column<decimal>(type: "numeric", nullable: false),
                    taxPercent = table.Column<decimal>(type: "numeric", nullable: false),
                    sortOrder = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_deal_product_rows", x => x.id);
                    table.ForeignKey(
                        name: "FK_deal_product_rows_deals_dealId",
                        column: x => x.dealId,
                        principalTable: "deals",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_deal_product_rows_products_productId",
                        column: x => x.productId,
                        principalTable: "products",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "invoice_line_items",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    invoiceId = table.Column<string>(type: "text", nullable: false),
                    productId = table.Column<string>(type: "text", nullable: true),
                    name = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    quantity = table.Column<decimal>(type: "numeric", nullable: false),
                    unit = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    unitPrice = table.Column<decimal>(type: "numeric", nullable: false),
                    discountPercent = table.Column<decimal>(type: "numeric", nullable: false),
                    taxPercent = table.Column<decimal>(type: "numeric", nullable: false),
                    sortOrder = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_invoice_line_items", x => x.id);
                    table.ForeignKey(
                        name: "FK_invoice_line_items_invoices_invoiceId",
                        column: x => x.invoiceId,
                        principalTable: "invoices",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_invoice_line_items_products_productId",
                        column: x => x.productId,
                        principalTable: "products",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_deal_product_rows_dealId",
                table: "deal_product_rows",
                column: "dealId");

            migrationBuilder.CreateIndex(
                name: "IX_deal_product_rows_productId",
                table: "deal_product_rows",
                column: "productId");

            migrationBuilder.CreateIndex(
                name: "IX_invoice_line_items_invoiceId",
                table: "invoice_line_items",
                column: "invoiceId");

            migrationBuilder.CreateIndex(
                name: "IX_invoice_line_items_productId",
                table: "invoice_line_items",
                column: "productId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "deal_product_rows");

            migrationBuilder.DropTable(
                name: "invoice_line_items");
        }
    }
}
