using ConexyAI.DbContext;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ConexyAI.Migrations;

[DbContext(typeof(DbConexy))]
[Migration("20261219120000_ChatMessageDisplayContent")]
public sealed class ChatMessageDisplayContent : Migration
{
    protected override void Up(MigrationBuilder m) =>
        m.AddColumn<string>("DisplayContent", "conexy_chat_message", type: "text", nullable: true);

    protected override void Down(MigrationBuilder m) =>
        m.DropColumn("DisplayContent", "conexy_chat_message");
}
