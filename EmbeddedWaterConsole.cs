using Godot;
using System;

internal partial class EmbeddedWaterConsole : VBoxContainer
{
    private readonly RichTextLabel _output = new() {
        Name = "WaterCommandOutput", AccessibilityName = "命令输出",
        CustomMinimumSize = new Vector2(0, 174), ScrollFollowing = true,
        SizeFlagsVertical = SizeFlags.ExpandFill, SelectionEnabled = true
    };
    private readonly LineEdit _entry = new() {
        Name = "WaterCommandInput", AccessibilityName = "输入控制台命令",
        PlaceholderText = "输入 water 查看命令", KeepEditingOnTextSubmit = true,
        CustomMinimumSize = new Vector2(0, 35), SizeFlagsHorizontal = SizeFlags.ExpandFill
    };
    private WaterConsole _console = null!;
    private Action _back = null!;
    private string[] _history = Array.Empty<string>(), _matches = Array.Empty<string>();
    private int _historyIndex = -1, _matchIndex = -1;
    private string _draft = "";

    internal void Bind(WaterConsole console, Action back)
    {
        _console = console;
        _back = back;
        var font = new SystemFont { FontNames = new[] { "Consolas", "Microsoft YaHei UI", "Noto Sans CJK SC" } };
        AddThemeConstantOverride("separation", 9);
        _output.AddThemeFontOverride("normal_font", font);
        _output.AddThemeFontSizeOverride("normal_font_size", 13);
        _output.AddThemeColorOverride("default_color", new Color("c6d7d9"));
        AddChild(_output);
        var row = new HBoxContainer();
        AddChild(row);
        _entry.AddThemeFontOverride("font", font);
        _entry.AddThemeFontSizeOverride("font_size", 14);
        row.AddChild(_entry);
        var submit = new Button {
            Name = "WaterCommandSubmit", Text = "执行", AccessibilityName = "执行命令",
            CustomMinimumSize = new Vector2(49, 35)
        };
        submit.AddThemeFontOverride("font", font);
        submit.AddThemeFontSizeOverride("font_size", 14);
        row.AddChild(submit);
        _console.LinePrinted += PrintLine;
        _console.OutputCleared += _output.Clear;
        _entry.TextSubmitted += Execute;
        submit.Pressed += () => Execute(_entry.Text);
        _entry.TextChanged += _ => ResetRecall();
        VisibilityChanged += ResetRecall;
        TreeExiting += () => {
            _console.LinePrinted -= PrintLine;
            _console.OutputCleared -= _output.Clear;
        };
    }

    internal void FocusEntry()
    {
        _entry.GrabFocus();
        _entry.Edit();
    }

    private void PrintLine(string line)
    {
        var color = line.StartsWith("> ", StringComparison.Ordinal) ? "a5e1d0" :
            line.StartsWith("ERROR:", StringComparison.Ordinal) ? "f9aa98" : "c6d7d9";
        _output.PushColor(new Color(color));
        _output.AddText(line + "\n");
        _output.Pop();
    }

    private void Execute(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) { FocusEntry(); return; }
        _entry.Clear();
        ResetRecall();
        _console.Execute(command);
        // Placement tools can close this page while dispatching.
        if (IsVisibleInTree() && !_console.IsOpen) FocusEntry();
    }

    public override void _Input(InputEvent ev)
    {
        if (ev is not InputEventKey { Pressed: true } key || !IsVisibleInTree() ||
            _console.IsOpen || !_entry.HasFocus() || _entry.HasImeText()) return;
        switch (key.Keycode) {
            case Key.Escape: _back(); break;
            case Key.Up: Recall(1); break;
            case Key.Down: Recall(-1); break;
            case Key.Tab when _entry.Text.Length > 0:
                if (!Complete(key.ShiftPressed)) return;
                break;
            default: return;
        }
        GetViewport().SetInputAsHandled();
    }

    private void ResetRecall()
    {
        _historyIndex = _matchIndex = -1;
        _matches = Array.Empty<string>();
    }

    private void Recall(int offset)
    {
        if (_historyIndex == -1) {
            _history = _console.History();
            _draft = _entry.Text;
        }
        _historyIndex = Math.Clamp(_historyIndex + offset, -1, _history.Length - 1);
        _matches = Array.Empty<string>();
        ReplaceEntry(_historyIndex == -1 ? _draft : _history[_historyIndex]);
    }

    private bool Complete(bool reverse)
    {
        if (_matches.Length == 0) {
            _matches = _console.Completions(_entry.Text);
            if (_matches.Length == 0) return false;
            _matchIndex = reverse ? _matches.Length - 1 : 0;
        } else {
            _matchIndex = Mathf.PosMod(_matchIndex + (reverse ? -1 : 1), _matches.Length);
        }
        _historyIndex = -1;
        ReplaceEntry(_matches[_matchIndex]);
        return true;
    }

    private void ReplaceEntry(string text)
    {
        _entry.Text = text;
        _entry.CaretColumn = int.MaxValue;
    }
}
