using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Pitwall.App.Infrastructure;
using Pitwall.Core.Models;

namespace Pitwall.App.ViewModels;

public static class TitleCaseHelper
{
    private static readonly TextInfo TextInfo = CultureInfo.InvariantCulture.TextInfo;

    /// <summary>
    /// Title-cases a string: "bristol fullpit" → "Bristol Fullpit".
    /// Handles separators like " -- " by title-casing each part.
    /// </summary>
    public static string ToTitleCase(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return input;
        // TextInfo.ToTitleCase lowercases first then capitalizes each word start.
        // It skips all-uppercase words (acronyms), but iRacing names are lowercase so this works.
        return TextInfo.ToTitleCase(input.ToLowerInvariant());
    }
}

public partial class SessionItem : ObservableObject
{
    public Session Model { get; }
    public SessionItem(Session m) { Model = m; }

    public long Id => Model.Id;
    public string TrackDisplay
    {
        get
        {
            var track = TitleCaseHelper.ToTitleCase(Model.TrackName);
            var config = TitleCaseHelper.ToTitleCase(Model.TrackConfig);
            return string.IsNullOrEmpty(config) ? track : $"{track} — {config}";
        }
    }
    public string CarDisplay => TitleCaseHelper.ToTitleCase(Model.CarName);
    public string Date => Model.StartedUtc.ToLocalTime().ToString("MMM d, yyyy  h:mm tt");
    public string TypeDisplay => Model.Type switch
    {
        SessionType.TestSession => "Testing",
        SessionType.TimeTrial => "Time Trial",
        SessionType.Qualifying => "Qualify",
        _ => Model.Type.ToString()
    };

    [ObservableProperty] private int _lapCount;
    [ObservableProperty] private float? _bestValidTime;

    public string SummaryDisplay => LapCount == 0
        ? "No laps"
        : $"{LapCount} lap{(LapCount == 1 ? "" : "s")}" +
          (BestValidTime is { } best ? $" · best {LapTimeConverter.FormatLapTime(best)}" : "");

    partial void OnLapCountChanged(int value) => OnPropertyChanged(nameof(SummaryDisplay));
    partial void OnBestValidTimeChanged(float? value) => OnPropertyChanged(nameof(SummaryDisplay));

    public bool Matches(string filter) =>
        string.IsNullOrWhiteSpace(filter)
        || TrackDisplay.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || CarDisplay.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || TypeDisplay.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || Model.DriverName.Contains(filter, StringComparison.OrdinalIgnoreCase);
}

/// <summary>One sector time in a lap row; IsBest marks the session's fastest time for that sector.</summary>
public sealed record SectorCell(string Text, bool IsBest);

public partial class LapItem : ObservableObject
{
    public Lap Model { get; }
    public LapItem(Lap m)
    {
        Model = m;
        _isReference = m.IsReference;
        _label = m.Label ?? "";
    }

    public long Id => Model.Id;
    public int LapNumber => Model.LapNumber;
    public float LapTimeSeconds => Model.LapTimeSeconds;
    public LapValidity Validity => Model.Validity;

    [ObservableProperty] private bool _isReference;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isCompared;
    [ObservableProperty] private bool _isBest;
    [ObservableProperty] private string _label;
    [ObservableProperty] private IReadOnlyList<SectorCell> _sectors = Array.Empty<SectorCell>();

    public string Source => Model.Details.Source.ToString();
    public string Quality => Model.Details.Warning ??
        $"{Source} · skipped ticks {Model.Details.MissedTicks?.ToString() ?? "—"} · largest gap {Model.Details.LongestGap * 1000:0} ms";
    public bool HasLabel => !string.IsNullOrEmpty(Label);
    partial void OnLabelChanged(string value)
    {
        Model.Label = string.IsNullOrEmpty(value) ? null : value;
        OnPropertyChanged(nameof(HasLabel));
    }

    partial void OnIsReferenceChanged(bool value) => Model.IsReference = value;
}
