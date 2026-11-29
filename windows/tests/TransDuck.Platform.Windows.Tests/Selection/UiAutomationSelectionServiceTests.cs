using TransDuck.Platform.Windows.Selection;

namespace TransDuck.Platform.Windows.Tests.Selection;

public sealed class UiAutomationSelectionServiceTests
{
    [Fact]
    public async Task DelayedDocumentSelection_IsReadBeforeClipboardFallback()
    {
        var reads = 0;
        var result = await UiAutomationSelectionService.ReadTextPatternWithRetryAsync(
            () => ++reads == 1
                ? SelectionReadResult.FallbackRequired("Document unavailable")
                : SelectionReadResult.FromTextPattern("sample"),
            () => true,
            CancellationToken.None);

        Assert.Equal("sample", result.Text);
        Assert.Equal(SelectionReadPath.TextPattern, result.Path);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task ForegroundChangeDuringLookup_DiscardsTextAndSkipsFallback()
    {
        var active = true;
        var result = await UiAutomationSelectionService.ReadTextPatternWithRetryAsync(
            () =>
            {
                active = false;
                return SelectionReadResult.FromTextPattern("sample");
            },
            () => active,
            CancellationToken.None);

        Assert.Equal(SelectionReadStatus.Cancelled, result.Status);
        Assert.Null(result.Text);
    }
}
