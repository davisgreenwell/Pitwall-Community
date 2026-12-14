using System.Windows.Media;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Pitwall.App.Infrastructure;
using Pitwall.Core.Analysis;
using Pitwall.Core.Models;

namespace Pitwall.App.ViewModels;

public sealed record RunRow(string Name, string Pace, string Fuel, string Conditions, string Trend,
    string Change, Lap Best, Lap Typical, PointCollection Times, PointCollection Medians);

public partial class MainViewModel
{
    [ObservableProperty] private IReadOnlyList<RunRow> _runs = [];
    [ObservableProperty] private string _runTitle = "Choose a session in Browser";
    [ObservableProperty] private string _runSummary = "";
    [ObservableProperty] private bool _similarConditions;
    [ObservableProperty] private bool _includeImports;
    private int _runVersion;
    partial void OnSimilarConditionsChanged(bool value) => RefreshRuns();
    partial void OnIncludeImportsChanged(bool value) => RefreshRuns();

    private async void RefreshRuns()
    {
        int version = ++_runVersion;
        Runs = [];
        RunSummary = "";
        if (Browser.SelectedSession is not { } current) { RunTitle = "Choose a session in Browser"; return; }
        var anchor = current.Model;
        RunTitle = $"{current.TrackDisplay}  /  {current.CarDisplay}";
        var temp = Browser.Laps.Select(l => l.Model.Details.TrackC).Average();
        if (SimilarConditions && !temp.HasValue)
        {
            RunSummary = "No track temperature was recorded for the selected session.";
            return;
        }
        bool imported = IncludeImports;
        float? condition = SimilarConditions ? temp : null;
        RunSummary = "Loading stints…";
        try
        {
            var rows = await Task.Run(() =>
            {
                var all = new List<RunRow>();
                float? previous = null;
                foreach (var s in App.SessionRepo.GetAll().Reverse().Where(s => s.TrackName == anchor.TrackName &&
                    s.TrackConfig == anchor.TrackConfig && s.CarPath == anchor.CarPath &&
                    (s.Id == anchor.Id || (s.Type == SessionType.Imported ? imported : s.DriverName == anchor.DriverName))))
                {
                    foreach (var run in StintAnalysis.Analyze(App.LapRepo.GetForSession(s.Id), condition))
                    {
                        var pts = run.Points;
                        var best = run.Best.LapTimeSeconds;
                        var last = pts[^1].Lap.Details;
                        var source = s.Type == SessionType.Imported ? "Imported" : s.Type.ToString();
                        var name = $"{s.StartedUtc.ToLocalTime():MMM d, yyyy · HH:mm}   /   {source}   /   Stint {run.Number}   ·   {s.DriverName}";
                        var pace = $"{LapTimeConverter.FormatLapTime(best)} best    ·    {run.Mean:0.000} s mean    ·    ±{run.Spread:0.000} s    ·    {pts.Count} clean";
                        var fuel = run.Burn.HasValue ? $"{run.Burn:0.00} L/lap" + (run.Range.HasValue ? $"   ·   ~{run.Range:0.0} laps left" : "") : "Fuel unavailable";
                        var conditions = (last.TrackC.HasValue ? $"Track {last.TrackC:0.#} °C" : "Track —") + (last.AirC.HasValue ? $"   ·   Air {last.AirC:0.#} °C" : "   ·   Air —");
                        string trend = string.Join("      ", pts.Select(p => $"L{p.Lap.LapNumber}  {p.Lap.LapTimeSeconds:0.000} / {p.Median:0.000}{(p.Outlier ? " *" : "")}"));
                        var change = previous.HasValue && s.Type != SessionType.Imported ? $"{best - previous:+0.000;-0.000;0} s vs prior stint" : "";
                        if (s.Type != SessionType.Imported) previous = best;
                        double min = best, span = Math.Max(.1, pts.Max(p => p.Lap.LapTimeSeconds) - min);
                        PointCollection Line(Func<StintPoint, float> value)
                        {
                            var line = new PointCollection(pts.Select((p, i) =>
                                new Point(8 + 984.0 * i / Math.Max(1, pts.Count - 1), 6 + 54 * (value(p) - min) / span)));
                            if (pts.Count == 1) line.Add(new Point(992, 6));
                            line.Freeze();
                            return line;
                        }
                        all.Add(new(name, pace, fuel, conditions, trend, change, run.Best, run.Typical,
                            Line(p => p.Lap.LapTimeSeconds), Line(p => p.Median)));
                    }
                }
                all.Reverse();
                return all;
            });
            if (version != _runVersion) return;
            Runs = rows;
            RunSummary = rows.Count == 0 ? "No clean laps match these filters." :
                $"{rows.Count} stint{(rows.Count == 1 ? "" : "s")}   ·   Lap time / rolling five-lap median in seconds   ·   * more than 3% from median";
        }
        catch (Exception ex) { if (version == _runVersion) RunSummary = ex.Message; }
    }

    [RelayCommand]
    private async Task CompareRunAsync(RunRow row)
    {
        if (Compare.HasLaps && !Views.PitwallDialog.Confirm("Compare stint", "Replace the current comparison with the stint’s best and most representative laps?", "Compare")) return;
        Compare.ClearAllLapsCommand.Execute(null);
        foreach (var lap in new[] { row.Best, row.Typical }.DistinctBy(l => l.Id))
        {
            var item = Browser.Laps.FirstOrDefault(x => x.Id == lap.Id) ?? new LapItem(lap);
            Browser.OpenLapCommand.Execute(item);
            if (!await Compare.LoadLapAsync(lap)) break;
        }
        SelectedTabIndex = 2;
    }
}
