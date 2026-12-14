namespace Pitwall.App.Infrastructure;

/// <summary>Display unit conversions, following the Units setting (Auto = iRacing's own setting).</summary>
public static class Units
{
    /// <summary>Raised when the unit preference changes so views can redraw.</summary>
    public static event EventHandler? Changed;

    public static bool Imperial => App.Settings.Units switch
    {
        UnitPreference.Imperial => true,
        UnitPreference.Metric => false,
        _ => (App.Capture?.DisplayUnits ?? App.Settings.LastIracingDisplayUnits) == 0
    };

    public static float Speed(float metersPerSecond) => metersPerSecond * (Imperial ? 2.23694f : 3.6f);
    public static string SpeedUnit => Imperial ? "mph" : "km/h";

    public static double Degrees(double radians) => radians * 180.0 / Math.PI;

    public static void NotifyChanged() => Changed?.Invoke(null, EventArgs.Empty);
}
