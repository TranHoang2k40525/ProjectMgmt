using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DeliveryIntelligence.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class CompleteDeliverySchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AiConversationMemoryEntry_AiConversationSession_Conversation~",
                table: "AiConversationMemoryEntry");

            migrationBuilder.AddForeignKey(
                name: "FK_AiConvMemory_Session",
                table: "AiConversationMemoryEntry",
                column: "ConversationSessionId",
                principalTable: "AiConversationSession",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AiConvMemory_Session",
                table: "AiConversationMemoryEntry");

            migrationBuilder.AddForeignKey(
                name: "FK_AiConversationMemoryEntry_AiConversationSession_Conversation~",
                table: "AiConversationMemoryEntry",
                column: "ConversationSessionId",
                principalTable: "AiConversationSession",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
