using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatDock.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddSftpBackupTarget : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EncryptedSftpPassword",
                table: "BackupTarget",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EncryptedSftpPrivateKey",
                table: "BackupTarget",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ManagedBy",
                table: "BackupTarget",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SftpDirectory",
                table: "BackupTarget",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SftpHost",
                table: "BackupTarget",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SftpHostKeyFingerprint",
                table: "BackupTarget",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SftpPort",
                table: "BackupTarget",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SftpUsername",
                table: "BackupTarget",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EncryptedSftpPassword",
                table: "BackupTarget");

            migrationBuilder.DropColumn(
                name: "EncryptedSftpPrivateKey",
                table: "BackupTarget");

            migrationBuilder.DropColumn(
                name: "ManagedBy",
                table: "BackupTarget");

            migrationBuilder.DropColumn(
                name: "SftpDirectory",
                table: "BackupTarget");

            migrationBuilder.DropColumn(
                name: "SftpHost",
                table: "BackupTarget");

            migrationBuilder.DropColumn(
                name: "SftpHostKeyFingerprint",
                table: "BackupTarget");

            migrationBuilder.DropColumn(
                name: "SftpPort",
                table: "BackupTarget");

            migrationBuilder.DropColumn(
                name: "SftpUsername",
                table: "BackupTarget");
        }
    }
}
