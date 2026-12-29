namespace VehicleVision.PleasanterTools.DbClient.Core.Tests;

public sealed class AttachmentReadTests
{
    [Theory]
    [InlineData("""[{"Guid":"ACEF5572ECD7459DB37C48D0F947682C"}]""", true)]
    [InlineData("""[{"Guid":"acef5572ecd7459db37c48d0f947682c","Deleted":false}]""", true)]
    [InlineData("""[{"Guid":"ACEF5572ECD7459DB37C48D0F947682C","Deleted":true}]""", false)]
    [InlineData("""[{"Guid":"ACEF5572ECD7459DB37C48D0F947682D"}]""", false)]
    [InlineData("""[{"Attachment":"ACEF5572ECD7459DB37C48D0F947682C"}]""", false)]
    [InlineData("""{"Guid":"ACEF5572ECD7459DB37C48D0F947682C"}""", false)]
    [InlineData("[null]", false)]
    [InlineData("[", false)]
    public void 添付一覧にある未削除のGUIDだけに一致する(string attachments, bool expected)
    {
        var guid = Guid.ParseExact("ACEF5572ECD7459DB37C48D0F947682C", "N");
        Assert.Equal(expected, ExtendedColumn.ContainsCurrentAttachment(attachments, guid));
    }

    [Fact]
    public async Task 許可済みサイト以外ではDB接続を開かない()
    {
        var client = new PleasanterDbClient(PleasanterDbms.PostgreSql,
            () => throw new InvalidOperationException("予期しない DB 接続"),
            [new(1, 100, PleasanterTable.Results)]);

        Assert.Null(await client.ReadAttachmentAsync(new(1, 10), 200, Guid.NewGuid()));
        Assert.Null(await client.ReadAttachmentAsync(new(2, 10), 100, Guid.NewGuid()));
    }
}
