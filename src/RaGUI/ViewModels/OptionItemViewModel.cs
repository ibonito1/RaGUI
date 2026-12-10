using System;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using RaGUI.Core.Robocopy;

namespace RaGUI.ViewModels;

/// <summary>One robocopy switch in the options editor, bound to a shared <see cref="RoboOptions"/>.</summary>
public partial class OptionItemViewModel : ObservableObject
{
    private readonly RoboOptions _options;
    private readonly Action _changed;
    private bool _refreshing;

    public OptionItemViewModel(OptionDef def, RoboOptions options, Action changed)
    {
        Def = def;
        _options = options;
        _changed = changed;
        Refresh();
    }

    public OptionDef Def { get; }
    public string Switch => Def.Switch;
    public string Title => Def.Title;
    public string Help => Def.Help + (Def.NeedsAdmin ? " Needs administrator rights." : "");
    public string Category => Def.Category;
    public bool IsFlag => Def.Kind == OptionKind.Flag;
    public bool HasValue => Def.Kind != OptionKind.Flag;
    public bool IsDestructive => Def.Danger == Danger.Destructive;
    public bool IsCaution => Def.Danger == Danger.Caution;
    public string ValueHint => Def.Kind switch
    {
        OptionKind.Letters => Def.Letters!,
        OptionKind.Number => Def.ValueOptional ? "n (optional)" : "n",
        OptionKind.List => "space-separated; quote names with spaces",
        OptionKind.Text => "value",
        _ => "",
    };

    [ObservableProperty] private bool isOn;
    [ObservableProperty] private string value = "";

    public void Refresh()
    {
        _refreshing = true;
        IsOn = _options.IsSet(Def.Switch);
        Value = Def.Kind == OptionKind.List
            ? string.Join(" ", _options.GetList(Def.Switch).Select(CommandLine.Quote))
            : _options.Get(Def.Switch) ?? "";
        _refreshing = false;
    }

    partial void OnIsOnChanged(bool on)
    {
        if (_refreshing) return;
        if (!on) _options.Remove(Def.Switch);
        else Apply();
        _changed();
    }

    partial void OnValueChanged(string v)
    {
        if (_refreshing) return;
        if (Def.Kind == OptionKind.Flag) return;
        if (string.IsNullOrWhiteSpace(v) && !(Def.Kind == OptionKind.Number && Def.ValueOptional))
        {
            if (IsOn) { _options.Remove(Def.Switch); _refreshing = true; IsOn = false; _refreshing = false; }
        }
        else
        {
            Apply();
            _refreshing = true;
            IsOn = true;
            _refreshing = false;
        }
        _changed();
    }

    private void Apply()
    {
        switch (Def.Kind)
        {
            case OptionKind.Flag:
                _options.Set(Def.Switch);
                break;
            case OptionKind.List:
                _options.SetList(Def.Switch, CommandLine.Split(Value));
                break;
            case OptionKind.Number:
                var digits = new string(Value.Where(char.IsDigit).ToArray());
                if (digits.Length > 0 && int.TryParse(digits, out var n))
                    _options.Set(Def.Switch, Math.Max(Def.Min, Math.Min(Def.Max, n)));
                else if (Def.ValueOptional) _options.Set(Def.Switch, "");
                break;
            default:
                _options.Set(Def.Switch, Value.Trim());
                break;
        }
    }
}
