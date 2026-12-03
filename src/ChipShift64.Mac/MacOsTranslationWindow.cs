using System.Diagnostics;
using ChipShift64.Mac.Native;
using Translator.Delivery;
using static ChipShift64.Mac.Native.ObjC;

namespace ChipShift64.Mac;

/// <summary>The graphical translator: choose CHIPS.EXE and an output, translate, follow progress.
/// Built from AppKit controls; main thread only.</summary>
internal sealed class MacOsTranslationWindow : IWindowEvents
{
    private const double Width = 720, Height = 340, Margin = 18, ButtonWidth = 190;
    private const nint FlexibleWidth = 2, FlexibleLeft = 1, FlexibleBottom = 8, FlexibleHeight = 16;

    private readonly nint _window, _content;
    private readonly nint _source, _destination, _browse, _chooseOutput, _translate, _cancel, _openFolder, _status, _progress;
    private CancellationTokenSource? _cancellation;
    private bool _closeWhenDone;

    public MacOsTranslationWindow()
    {
        _window = Msg(Msg(Class("NSWindow"), "alloc"), "initWithContentRect:styleMask:backing:defer:", new CGRect(0, 0, Width, Height), 1 | 2 | 4 | 8, 2, false);
        Msg(_window, "setReleasedWhenClosed:", false);
        Msg(_window, "setTitle:", Str("ChipShift64"));
        Msg(_window, "setContentMinSize:", new CGSize(640, 330));
        _content = Msg(_window, "contentView");

        double fieldWidth = Width - Margin * 2 - ButtonWidth - 10;
        Label("Translate your original Chip’s Challenge into a native macOS application.", 18, 20);
        Label("Original application", 52, 17);
        _source = Field("Original CHIPS.EXE", 74, fieldWidth);
        _browse = Button("Choose CHIPS.EXE…", Width - Margin - ButtonWidth, 70, ButtonWidth, FlexibleLeft, SelectSource);
        Label("Output (existing files are never replaced)", 110, 17);
        _destination = Field("Output macOS application", 132, fieldWidth);
        _chooseOutput = Button("Change output…", Width - Margin - ButtonWidth, 128, ButtonWidth, FlexibleLeft, SelectOutput);
        _translate = Button("Translate", Margin, 170, 110, 0, () => _ = TranslateAsync());
        _cancel = Button("Cancel", Margin + 118, 170, 100, 0, CancelTranslation);
        _openFolder = Button("Open output folder", Margin + 226, 170, 170, 0, OpenOutputFolder);
        _progress = Msg(Msg(Class("NSProgressIndicator"), "alloc"), "initWithFrame:", Frame(Margin, 210, Width - Margin * 2, 12));
        Msg(_progress, "setIndeterminate:", true);
        Msg(_progress, "setStyle:", (nint)0);
        Msg(_progress, "setHidden:", true);
        Add(_progress, FlexibleWidth);
        _status = Msg(Class("NSTextField"), "wrappingLabelWithString:", Str("Choose your original CHIPS.EXE to begin."));
        Msg(_status, "setFrame:", Frame(Margin, 232, Width - Margin * 2, Height - 232 - Margin));
        Add(_status, FlexibleWidth | FlexibleHeight);
        Enable(_chooseOutput, false);
        Enable(_translate, false);
        Enable(_cancel, false);
        Enable(_openFolder, false);

        AppKit.Observe(_window, this);
        Msg(_window, "center");
        Msg(_window, "makeKeyAndOrderFront:", 0);
        MainThread.Post(SelectSource);
    }

    /// <summary>A frame measured from the top of the content area.</summary>
    private static CGRect Frame(double x, double top, double width, double height) => new(x, Height - top - height, width, height);

    private void Add(nint view, nint resizing)
    {
        Msg(view, "setAutoresizingMask:", resizing | FlexibleBottom);
        Msg(_content, "addSubview:", view);
    }

    private void Label(string text, double top, double height)
    {
        nint label = Msg(Class("NSTextField"), "labelWithString:", Str(text));
        Msg(label, "setFrame:", Frame(Margin, top, Width - Margin * 2, height));
        Add(label, FlexibleWidth);
    }

    private nint Field(string placeholder, double top, double width)
    {
        nint field = Msg(Msg(Class("NSTextField"), "alloc"), "initWithFrame:", Frame(Margin, top, width, 24));
        Msg(field, "setEditable:", false);
        Msg(field, "setSelectable:", true);
        Msg(field, "setPlaceholderString:", Str(placeholder));
        Add(field, FlexibleWidth);
        return field;
    }

    private nint Button(string title, double x, double top, double width, nint resizing, Action action)
    {
        nint button = Msg(Class("NSButton"), "buttonWithTitle:target:action:", Str(title), 0, 0);
        Msg(button, "setFrame:", Frame(x, top, width, 32));
        AppKit.SetAction(button, action);
        Add(button, resizing);
        return button;
    }

    private static void Enable(nint control, bool enabled) => Msg(control, "setEnabled:", enabled);

    private static string Text(nint field) => FromStr(Msg(field, "stringValue")) ?? "";

    private void SetStatus(string text) => Msg(_status, "setStringValue:", Str(text));

    private void SelectSource()
    {
        nint panel = Msg(Class("NSOpenPanel"), "openPanel");
        Msg(panel, "setTitle:", Str("Choose your original CHIPS.EXE"));
        Msg(panel, "setCanChooseFiles:", true);
        Msg(panel, "setCanChooseDirectories:", false);
        Msg(panel, "setAllowsMultipleSelection:", false);
        Msg(panel, "setAllowedFileTypes:", Types("exe", "EXE"));
        string? source = Msg(panel, "runModal") == 1
            ? FromStr(Msg(Msg(panel, "URL"), "path"))
            : null;
        if (source is null)
        {
            return;
        }

        Msg(_source, "setStringValue:", Str(source));
        Msg(_destination, "setStringValue:", Str(Path.Combine(Path.GetDirectoryName(source)!, "CHIPS.app")));
        Enable(_chooseOutput, true);
        Enable(_translate, true);
        Enable(_openFolder, false);
        SetStatus("Ready. Original data, saves and existing output files will be preserved.");
    }

    private void SelectOutput()
    {
        nint panel = Msg(Class("NSSavePanel"), "savePanel");
        Msg(panel, "setTitle:", Str("Choose a new application name"));
        Msg(panel, "setNameFieldStringValue:", Str(Path.GetFileName(Text(_destination))));
        Msg(panel, "setAllowedFileTypes:", Types("app"));
        if (Path.GetDirectoryName(Text(_source)) is { Length: > 0 } folder)
        {
            Msg(panel, "setDirectoryURL:", Msg(Class("NSURL"), "fileURLWithPath:", Str(folder)));
        }

        if (Msg(panel, "runModal") == 1 && FromStr(Msg(Msg(panel, "URL"), "path")) is { } output)
        {
            Msg(_destination, "setStringValue:", Str(output));
            Enable(_openFolder, false);
        }
    }

    private static nint Types(params string[] extensions)
    {
        nint array = Msg(Class("NSMutableArray"), "array");
        foreach (string extension in extensions)
        {
            Msg(array, "addObject:", Str(extension));
        }

        return array;
    }

    private async Task TranslateAsync()
    {
        _cancellation = new CancellationTokenSource();
        Enable(_browse, false);
        Enable(_chooseOutput, false);
        Enable(_translate, false);
        Enable(_openFolder, false);
        Enable(_cancel, true);
        Msg(_progress, "setHidden:", false);
        Msg(_progress, "startAnimation:", 0);
        try
        {
            CancellationTokenSource current = _cancellation;
            // Created on the main thread, so reports arrive there.
            var reporter = new Progress<TranslationProgress>(progress =>
            {
                if (_cancellation == current && !current.IsCancellationRequested)
                {
                    SetStatus(progress.Message);
                }
            });
            var result = await new TranslationService().TranslateAsync(new(Text(_source), Text(_destination), TranslationTarget.MacOsCurrentArchitecture), reporter, current.Token);
            SetStatus($"Created {result.Output}.");
            Enable(_openFolder, true);
        }
        catch (OperationCanceledException)
        {
            SetStatus("Cancelled. Existing files were preserved.");
        }
        catch (Exception error)
        {
            SetStatus("Translation failed: " + error.Message);
            if (!_closeWhenDone)
            {
                AppKit.Alert("Translation could not complete", error.Message, [("OK", 1)], 0, 1, critical: true);
            }
        }
        finally
        {
            _cancellation.Dispose();
            _cancellation = null;
            Msg(_progress, "stopAnimation:", 0);
            Msg(_progress, "setHidden:", true);
            Enable(_cancel, false);
            Enable(_browse, true);
            Enable(_chooseOutput, true);
            Enable(_translate, true);
            if (_closeWhenDone)
            {
                Msg(_window, "close");
            }
        }
    }

    private void CancelTranslation()
    {
        _cancellation?.Cancel();
        Enable(_cancel, false);
        SetStatus("Cancelling; staged files will be removed…");
    }

    private void OpenOutputFolder()
    {
        var start = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
        start.ArgumentList.Add(Path.GetDirectoryName(Text(_destination))!);
        Process.Start(start);
    }

    /// <summary>Quitting during a translation cancels it first; the window then closes itself.</summary>
    public bool ShouldTerminate() => ((IWindowEvents)this).ShouldClose();

    bool IWindowEvents.ShouldClose()
    {
        if (_cancellation is null)
        {
            return true;
        }

        _closeWhenDone = true;
        _cancellation.Cancel();
        SetStatus("Cancelling before closing…");
        return false;
    }
}
