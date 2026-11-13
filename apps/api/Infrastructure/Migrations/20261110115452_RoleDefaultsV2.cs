using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BusinessOS.Infrastructure.Migrations
{
    /// <summary>
    /// Data only: applies the new default permissions (SystemRoles) to the system roles Manager, Member and
    /// ReadOnly of every existing company. See RoleDefaultsSql.
    /// </summary>
    public partial class RoleDefaultsV2 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var statement in RoleDefaultsSql.Statements())
            {
                migrationBuilder.Sql(statement);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Not reversible: the previous grants were whatever each company had; Admins can edit roles in Settings.
        }
    }
}
