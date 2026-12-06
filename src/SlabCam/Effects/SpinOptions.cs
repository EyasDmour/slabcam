namespace SlabCam.Effects;

public sealed record SpinOptions(
    TimeSpan Duration,
    double MinScale = 0.5,
    double FocalLength = 2.0,
    double Turns = 1.0,
    double MaxAxisZ = 0.45,
    bool DrawCardRim = true
)
{
    public static SpinOptions Default { get; } = new(TimeSpan.FromMilliseconds(1700));
}
