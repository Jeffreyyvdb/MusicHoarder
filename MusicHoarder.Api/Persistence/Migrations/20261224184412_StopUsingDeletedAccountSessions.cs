using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <summary>
/// A phone asks about the account ids it keeps music for, so no ended session has to be remembered. The table
/// DeletedAccountSessions stays, empty: the version this one replaces still uses it during a deploy. A later
/// release can drop it.
/// </summary>
public partial class _20261224184412_StopUsingDeletedAccountSessions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Nothing removes its rows any more, and they are about people who asked to be forgotten.
        migrationBuilder.Sql("DELETE FROM \"DeletedAccountSessions\";");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
    }
}
