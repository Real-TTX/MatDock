using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatDock.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddFtpBackupTarget : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EncryptedFtpPassword",
                table: "BackupTarget",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FtpCertificateFingerprint",
                table: "BackupTarget",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FtpDirectory",
                table: "BackupTarget",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "FtpEncryption",
                table: "BackupTarget",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FtpHost",
                table: "BackupTarget",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "FtpPort",
                table: "BackupTarget",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FtpUsername",
                table: "BackupTarget",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EncryptedFtpPassword",
                table: "BackupTarget");

            migrationBuilder.DropColumn(
                name: "FtpCertificateFingerprint",
                table: "BackupTarget");

            migrationBuilder.DropColumn(
                name: "FtpDirectory",
                table: "BackupTarget");

            migrationBuilder.DropColumn(
                name: "FtpEncryption",
                table: "BackupTarget");

            migrationBuilder.DropColumn(
                name: "FtpHost",
                table: "BackupTarget");

            migrationBuilder.DropColumn(
                name: "FtpPort",
                table: "BackupTarget");

            migrationBuilder.DropColumn(
                name: "FtpUsername",
                table: "BackupTarget");
        }
    }
}
