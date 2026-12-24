using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicHoarder.Api.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261223115317_AddLibraryWriteEventAlbumFolderIndex : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_LibraryWriteEvents_OwnerUserId_AlbumFolder_Kind",
            table: "LibraryWriteEvents",
            columns: new[] { "OwnerUserId", "AlbumFolder", "Kind" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_LibraryWriteEvents_OwnerUserId_AlbumFolder_Kind",
            table: "LibraryWriteEvents");
    }
}
