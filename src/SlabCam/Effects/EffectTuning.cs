using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SlabCam.Effects;

/// <summary>
/// One adjustable number of an effect. Effects read <see cref="Value"/> every frame, so a slider
/// change applies immediately; values are saved by <see cref="Key"/> in the settings file.
/// </summary>
public sealed class TuningParameter(
    string key,
    string labelKey,
    double min,
    double max,
    double defaultValue,
    string format = "0.00",
    bool common = false,
    double step = 0
) : ObservableObject
{
    public string Key => key;
    public string LabelKey => labelKey;
    public double Min => min;
    public double Max => max;

    /// <summary>Values snap to multiples of this; 0 means any value.</summary>
    public double Step => step;

    /// <summary>Shown right under its effect; the rest live in the Tune Effects panel.</summary>
    public bool IsCommon => common;
    public double Default { get; } = defaultValue;

    private double _value = defaultValue;

    public double Value
    {
        get => _value;
        set
        {
            if (step > 0)
                value = Math.Round(value / step) * step;
            if (SetProperty(ref _value, Math.Clamp(value, min, max)))
                OnPropertyChanged(nameof(ValueText));
        }
    }

    public string ValueText => Value.ToString(format, CultureInfo.InvariantCulture);

    public float F => (float)Value;
}

/// <summary>The parameters of one effect, shown together under one heading.</summary>
public sealed record TuningGroup(string LabelKey, IReadOnlyList<TuningParameter> Parameters)
{
    public void ResetToDefaults()
    {
        foreach (TuningParameter p in Parameters)
            p.Value = p.Default;
    }
}

public interface ITunable
{
    TuningGroup Tuning { get; }
}
