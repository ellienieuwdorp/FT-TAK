namespace FrostTak.Api.Tests;

public class GatewayLogStoreTests
{
    [Fact]
    public void FormatCombined_PrefixesEveryLineWithGatewayName()
    {
        var log = "2026/12/01 10:44:00 first\n2026/12/01 10:44:01 second\n";

        var text = GatewayLogStore.FormatCombined("FT-TAC-GW-1", log);

        Assert.Equal(
            "[FT-TAC-GW-1] 2026/12/01 10:44:00 first\n" +
            "[FT-TAC-GW-1] 2026/12/01 10:44:01 second\n",
            text);
    }

    [Fact]
    public void FormatCombined_HandlesCrLfAndPreservesBlankLines()
    {
        var log = "one\r\n\r\ntwo";

        var text = GatewayLogStore.FormatCombined("mata-mesh", log);

        Assert.Equal("[mata-mesh] one\n\n[mata-mesh] two\n", text);
    }

    [Fact]
    public void FormatCombined_EmptyLog_ReturnsEmpty()
    {
        Assert.Equal("", GatewayLogStore.FormatCombined("gw", ""));
    }
}
