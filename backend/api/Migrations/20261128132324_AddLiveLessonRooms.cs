using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace api.Migrations
{
    /// <inheritdoc />
    public partial class AddLiveLessonRooms : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "LiveEnabled",
                table: "Lessons",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "LiveLessonRooms",
                columns: table => new
                {
                    LessonId = table.Column<int>(type: "int", nullable: false),
                    Provider = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: false),
                    RoomKey = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    State = table.Column<int>(type: "int", nullable: false),
                    ClosesAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    SessionId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LiveLessonRooms", x => x.LessonId);
                    table.ForeignKey(
                        name: "FK_LiveLessonRooms_Lessons_LessonId",
                        column: x => x.LessonId,
                        principalTable: "Lessons",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "LiveLessonCleanup",
                columns: table => new
                {
                    SessionId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    LessonId = table.Column<int>(type: "int", nullable: false),
                    RetryAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Attempts = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LiveLessonCleanup", x => x.SessionId);
                    table.ForeignKey(
                        name: "FK_LiveLessonCleanup_LiveLessonRooms_LessonId",
                        column: x => x.LessonId,
                        principalTable: "LiveLessonRooms",
                        principalColumn: "LessonId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_LiveLessonCleanup_LessonId",
                table: "LiveLessonCleanup",
                column: "LessonId");

            migrationBuilder.CreateIndex(
                name: "IX_LiveLessonCleanup_RetryAt",
                table: "LiveLessonCleanup",
                column: "RetryAt");

            migrationBuilder.CreateIndex(
                name: "IX_LiveLessonRooms_RoomKey",
                table: "LiveLessonRooms",
                column: "RoomKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LiveLessonRooms_State_ClosesAt",
                table: "LiveLessonRooms",
                columns: new[] { "State", "ClosesAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LiveLessonCleanup");

            migrationBuilder.DropTable(
                name: "LiveLessonRooms");

            migrationBuilder.DropColumn(
                name: "LiveEnabled",
                table: "Lessons");
        }
    }
}
