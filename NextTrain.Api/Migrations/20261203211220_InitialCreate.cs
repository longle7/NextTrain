using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NextTrain.Api.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "LiveActivityTokens",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    CommuteId = table.Column<int>(type: "INTEGER", nullable: false),
                    Token = table.Column<string>(type: "TEXT", maxLength: 400, nullable: false),
                    EndsAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LiveActivityTokens", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PushDevices",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Token = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LastSeenAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PushDevices", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SentNotifications",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    AlertId = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    SentAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SentNotifications", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Stations",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    MbtaStopId = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Latitude = table.Column<double>(type: "REAL", nullable: false),
                    Longitude = table.Column<double>(type: "REAL", nullable: false),
                    RouteId = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    BusRoutes = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    IsAccessible = table.Column<bool>(type: "INTEGER", nullable: true),
                    AverageWeekdayBoardings = table.Column<int>(type: "INTEGER", nullable: true),
                    Landmark = table.Column<string>(type: "TEXT", maxLength: 60, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Stations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "UserCommutes",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    StationId = table.Column<int>(type: "INTEGER", nullable: false),
                    RouteId = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    DirectionId = table.Column<int>(type: "INTEGER", nullable: false),
                    TransferStationId = table.Column<int>(type: "INTEGER", nullable: true),
                    TransferRouteId = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                    TransferDirectionId = table.Column<int>(type: "INTEGER", nullable: true),
                    TransferMinutes = table.Column<int>(type: "INTEGER", nullable: true),
                    TransferFromStationId = table.Column<int>(type: "INTEGER", nullable: true),
                    WindowStartLocal = table.Column<TimeSpan>(type: "TEXT", nullable: false),
                    WindowEndLocal = table.Column<TimeSpan>(type: "TEXT", nullable: false),
                    ActiveDays = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserCommutes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_UserCommutes_Stations_StationId",
                        column: x => x.StationId,
                        principalTable: "Stations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_UserCommutes_Stations_TransferFromStationId",
                        column: x => x.TransferFromStationId,
                        principalTable: "Stations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_UserCommutes_Stations_TransferStationId",
                        column: x => x.TransferStationId,
                        principalTable: "Stations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_LiveActivityTokens_Token",
                table: "LiveActivityTokens",
                column: "Token",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LiveActivityTokens_UserId",
                table: "LiveActivityTokens",
                column: "UserId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PushDevices_Token",
                table: "PushDevices",
                column: "Token",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PushDevices_UserId",
                table: "PushDevices",
                column: "UserId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SentNotifications_SentAtUtc",
                table: "SentNotifications",
                column: "SentAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_SentNotifications_UserId_AlertId",
                table: "SentNotifications",
                columns: new[] { "UserId", "AlertId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Stations_MbtaStopId",
                table: "Stations",
                column: "MbtaStopId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_UserCommutes_StationId",
                table: "UserCommutes",
                column: "StationId");

            migrationBuilder.CreateIndex(
                name: "IX_UserCommutes_TransferFromStationId",
                table: "UserCommutes",
                column: "TransferFromStationId");

            migrationBuilder.CreateIndex(
                name: "IX_UserCommutes_TransferStationId",
                table: "UserCommutes",
                column: "TransferStationId");

            migrationBuilder.CreateIndex(
                name: "IX_UserCommutes_UserId",
                table: "UserCommutes",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LiveActivityTokens");

            migrationBuilder.DropTable(
                name: "PushDevices");

            migrationBuilder.DropTable(
                name: "SentNotifications");

            migrationBuilder.DropTable(
                name: "UserCommutes");

            migrationBuilder.DropTable(
                name: "Stations");
        }
    }
}
