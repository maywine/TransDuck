using System.Runtime.InteropServices;
using System.Text;
using TransDuck.Platform.Windows.Clipboard;
using TransDuck.Platform.Windows.Interop;
using Windows.Win32;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Accessibility;

namespace TransDuck.Platform.Windows.Selection;

/// <summary>
/// Reads the selection from the focused control or its document before trying Ctrl+C.
/// </summary>
public sealed class UiAutomationSelectionService
{
    private static readonly Guid UiAutomationClassId = new("FF48DBA4-60EF-4201-AA87-54103EEF594E");
    private const int TextPatternAttempts = 4;
    private static readonly TimeSpan TextPatternRetryDelay = TimeSpan.FromMilliseconds(80);
    private readonly ClipboardCopyFallback _clipboardFallback;

    public UiAutomationSelectionService(ClipboardCopyFallback clipboardFallback)
    {
        _clipboardFallback = clipboardFallback;
    }

    public async Task<SelectionReadResult> ReadAsync(CancellationToken cancellationToken)
    {
        var sourceWindow = Win32InputNative.GetForegroundWindow();
        bool SourceWindowIsActive() => sourceWindow != IntPtr.Zero && Win32InputNative.GetForegroundWindow() == sourceWindow;

        var automation = await ReadTextPatternWithRetryAsync(TryReadTextPattern, SourceWindowIsActive, cancellationToken);
        if (automation.Status != SelectionReadStatus.FallbackRequired)
        {
            return automation;
        }

        var fallback = await _clipboardFallback.TryReadAsync(sourceWindow, cancellationToken);
        return fallback.Status switch
        {
            ClipboardCopyStatus.Succeeded => SelectionReadResult.FromClipboard(
                fallback.Text!,
                fallback.UnsupportedClipboardFormats,
                fallback.Restoration),
            ClipboardCopyStatus.Cancelled => SelectionReadResult.Cancelled(
                fallback.UnsupportedClipboardFormats,
                fallback.Restoration),
            _ => SelectionReadResult.Failed(
                fallback.ErrorMessage ?? automation.Detail ?? "无法读取当前选区。",
                fallback.UnsupportedClipboardFormats,
                fallback.Restoration),
        };
    }

    internal static async Task<SelectionReadResult> ReadTextPatternWithRetryAsync(
        Func<SelectionReadResult> readSelection,
        Func<bool> sourceWindowIsActive,
        CancellationToken cancellationToken)
    {
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                if (!sourceWindowIsActive())
                {
                    return SelectionReadResult.CancelledBeforeCopy();
                }

                // Keep UIA calls off the window's STA message loop.
                var result = await Task.Run(readSelection, cancellationToken);
                if (!sourceWindowIsActive() || cancellationToken.IsCancellationRequested)
                {
                    return SelectionReadResult.CancelledBeforeCopy();
                }

                if (result.Status != SelectionReadStatus.FallbackRequired || attempt == TextPatternAttempts)
                {
                    return result;
                }

                // Chromium can publish its focused document shortly after the first UIA request.
                await Task.Delay(TextPatternRetryDelay, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return SelectionReadResult.CancelledBeforeCopy();
        }
    }

    private static SelectionReadResult TryReadTextPattern()
    {
        IUIAutomation? automation = null;
        IUIAutomationElement? focused = null;
        IUIAutomationCondition? documentCondition = null;
        IUIAutomationTreeWalker? walker = null;
        IUIAutomationElement? document = null;
        try
        {
            PInvoke.CoCreateInstance<IUIAutomation>(
                    in UiAutomationClassId,
                    null!,
                    CLSCTX.CLSCTX_INPROC_SERVER,
                    out automation)
                .ThrowOnFailure();
            focused = automation.GetFocusedElement();
            if (focused is null)
            {
                return SelectionReadResult.FallbackRequired("UI Automation 没有返回焦点控件。");
            }

            var text = ReadSelection(focused);
            if (text.Length == 0 && focused.CurrentControlType is not
                (UIA_CONTROLTYPE_ID.UIA_EditControlTypeId or UIA_CONTROLTYPE_ID.UIA_DocumentControlTypeId))
            {
                // A link can have keyboard focus while its containing document owns the selection.
                documentCondition = automation.CreatePropertyCondition(
                    UIA_PROPERTY_ID.UIA_ControlTypePropertyId, (int)UIA_CONTROLTYPE_ID.UIA_DocumentControlTypeId);
                walker = automation.CreateTreeWalker(documentCondition);
                document = walker.NormalizeElement(focused);
                if (document?.CurrentControlType == UIA_CONTROLTYPE_ID.UIA_DocumentControlTypeId)
                {
                    text = ReadSelection(document);
                }
            }

            return text.Length == 0
                ? SelectionReadResult.FallbackRequired("UI Automation 没有返回可读取的选区。")
                : SelectionReadResult.FromTextPattern(text);
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException or InvalidCastException)
        {
            return SelectionReadResult.FallbackRequired($"UI Automation 访问失败：{exception.Message}");
        }
        finally
        {
            ReleaseComObject(document);
            ReleaseComObject(walker);
            ReleaseComObject(documentCondition);
            ReleaseComObject(focused);
            ReleaseComObject(automation);
        }
    }

    private static string ReadSelection(IUIAutomationElement element)
    {
        var rawPattern = element.GetCurrentPattern(UIA_PATTERN_ID.UIA_TextPatternId);
        IUIAutomationTextRangeArray? ranges = null;
        try
        {
            if (rawPattern is not IUIAutomationTextPattern textPattern)
            {
                return string.Empty;
            }

            ranges = textPattern.GetSelection();
            if (ranges is null)
            {
                return string.Empty;
            }

            var text = new StringBuilder();
            for (var index = 0; index < ranges.Length; index++)
            {
                var range = ranges.GetElement(index);
                try
                {
                    var value = range.GetText(-1);
                    try
                    {
                        text.Append(value.ToString());
                    }
                    finally
                    {
                        PInvoke.SysFreeString(value);
                    }
                }
                finally
                {
                    ReleaseComObject(range);
                }
            }

            return text.ToString();
        }
        finally
        {
            ReleaseComObject(ranges);
            ReleaseComObject(rawPattern);
        }
    }

    private static void ReleaseComObject(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
        {
            Marshal.ReleaseComObject(value);
        }
    }
}

public sealed record SelectionReadResult(
    string? Text,
    SelectionReadPath Path,
    SelectionReadStatus Status,
    string? Detail,
    IReadOnlyList<string> UnsupportedClipboardFormats,
    ClipboardRestorationResult ClipboardRestoration)
{
    public static SelectionReadResult FromTextPattern(string text) =>
        new(text, SelectionReadPath.TextPattern, SelectionReadStatus.Succeeded, null, [],
            ClipboardRestorationResult.NotAttempted());

    public static SelectionReadResult FromClipboard(
        string text,
        IReadOnlyList<string> unsupportedFormats,
        ClipboardRestorationResult restoration) =>
        new(text, SelectionReadPath.ClipboardCopy, SelectionReadStatus.Succeeded, null, unsupportedFormats,
            restoration);

    public static SelectionReadResult FallbackRequired(string detail) =>
        new(null, SelectionReadPath.None, SelectionReadStatus.FallbackRequired, detail, [],
            ClipboardRestorationResult.NotAttempted());

    public static SelectionReadResult Failed(
        string detail,
        IReadOnlyList<string> unsupportedFormats,
        ClipboardRestorationResult restoration) =>
        new(null, SelectionReadPath.ClipboardCopy, SelectionReadStatus.Failed, detail, unsupportedFormats,
            restoration);

    public static SelectionReadResult Cancelled(
        IReadOnlyList<string> unsupportedFormats,
        ClipboardRestorationResult restoration) =>
        new(null, SelectionReadPath.ClipboardCopy, SelectionReadStatus.Cancelled, null, unsupportedFormats,
            restoration);

    internal static SelectionReadResult CancelledBeforeCopy() =>
        new(null, SelectionReadPath.None, SelectionReadStatus.Cancelled, null, [],
            ClipboardRestorationResult.NotAttempted());
}

public enum SelectionReadPath
{
    None,
    TextPattern,
    ClipboardCopy,
}

public enum SelectionReadStatus
{
    Succeeded,
    FallbackRequired,
    Failed,
    Cancelled,
}
