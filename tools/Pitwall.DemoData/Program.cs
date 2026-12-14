using System.Globalization;
using Microsoft.Data.Sqlite;
using Pitwall.Core.Capture;
using Pitwall.Core.Models;
using Pitwall.DemoData;
using Pitwall.Storage;
using Pitwall.Storage.Blobs;
using static Pitwall.DemoData.Segment;

// Fills a separate Pitwall data folder with simulated sessions for testing and screenshots.
// Usage: Pitwall.DemoData [folder] [--force] [--track-csv folder]

var force = args.Contains("--force");
var csvIndex = Array.IndexOf(args, "--track-csv");
var csvFolder = csvIndex >= 0 && csvIndex + 1 < args.Length ? args[csvIndex + 1] : null;
var positional = args.Where((a, i) => !a.StartsWith("--") && (csvIndex < 0 || i != csvIndex + 1)).ToArray();
var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
var output = Path.GetFullPath(positional.FirstOrDefault() ?? Path.Combine(localAppData, "GreenDelta", "Pitwall-Demo"));
var realRoot = Path.GetFullPath(Path.Combine(localAppData, "GreenDelta", "Pitwall"));

if (string.Equals(Path.TrimEndingDirectorySeparator(output), realRoot, StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine($"Refusing to write demo data into the real Pitwall data folder ({realRoot}).");
    return 1;
}
if (File.Exists(Path.Combine(output, "pitwall.db")))
{
    if (!force)
    {
        Console.Error.WriteLine($"{output} already has a Pitwall database. Pass --force to replace it.");
        return 1;
    }
    // Keep existing settings and logs when regenerating demo data.
    foreach (var file in new[] { "pitwall.db", "pitwall.db-wal", "pitwall.db-shm" })
        File.Delete(Path.Combine(output, file));
    foreach (var folder in new[] { "laps", "Share" })
        if (Directory.Exists(Path.Combine(output, folder))) Directory.Delete(Path.Combine(output, folder), recursive: true);
}

var gallatin = new DemoTrack
{
    Name = "Riverside Motor Park", Config = "Grand Prix", SectorStarts = [0f, 0.32f, 0.67f]
}.Build([
    Straight(350),
    Left(35, 90),      // T1
    Straight(180),
    Left(60, 40),      // T2
    Straight(120),
    Right(40, 45),     // T3
    Straight(30),
    Left(40, 45),      // T4
    Straight(250),
    Left(90, 70),      // T5
    Straight(150),
    Right(50, 80),     // T6
    Straight(100),
    Left(30, 120),     // T7 hairpin
    Straight(300),
    Left(120, 40),     // T8
    Straight(200),
    Left(45, 60),      // T9
    Straight(120),
    Right(60, 70),     // T10
    Straight(100),
    Left(55, 90),      // T11
    Straight(350)
], closeA: 8, closeB: 14);

var cumberland = new DemoTrack
{
    Name = "Cumberland Ridge", Config = "Full Course", SectorStarts = [0f, 0.26f, 0.51f, 0.77f]
}.Build([
    Straight(250),
    Right(25, 100),    // T1
    Straight(140),
    Left(40, 60),      // T2
    Straight(80),
    Right(35, 90),     // T3
    Straight(200),
    Right(80, 60),     // T4
    Straight(60),
    Left(30, 80),      // T5
    Straight(120),
    Right(45, 110),    // T6
    Straight(180),
    Right(60, 90),     // T7
    Straight(90),
    Left(50, 40),      // T8
    Straight(100),
    Right(40, 90),     // T9
    Straight(250)
], closeA: 6, closeB: 12);

var sumner = new DemoTrack
{
    Name = "Hollow Creek Speedway", Config = "Oval", SectorStarts = [0f, 0.5f],
    GripScale = 1.6, PitSpeed = 15.6, PitEntryPct = 0.86, PitExitPct = 0.14
}.Build([Straight(95), Left(76, 180), Straight(190), Left(76, 180), Straight(95)], closeA: -1, closeB: -1);

if (csvFolder is not null)
{
    Directory.CreateDirectory(csvFolder);
    foreach (var track in new[] { gallatin, cumberland, sumner })
    {
        var lines = Enumerable.Range(0, track.Points).Where(i => i % 5 == 0)
            .Select(i => string.Create(CultureInfo.InvariantCulture, $"{track.X[i]:F1},{track.Y[i]:F1},{track.CornerAt[i]}"));
        File.WriteAllLines(Path.Combine(csvFolder, $"{track.Name}.csv"), lines);
    }
}

var mx5 = new DemoCar("Global Mazda MX-5 Cup", "mx5 mx52016", TopSpeed: 56, PowerPerMass: 105, TractionAccel: 6.5,
    LateralGrip: 12.5, BrakeDecel: 11, GearTopSpeeds: [14.5, 22.5, 31, 39.5, 48, 57], Redline: 7200,
    Wheelbase: 2.31, SteeringRatio: 15);
var porsche = new DemoCar("Porsche 911 GT3 Cup (992)", "porsche992cup", TopSpeed: 77, PowerPerMass: 300, TractionAccel: 8,
    LateralGrip: 16.5, BrakeDecel: 15, GearTopSpeeds: [20, 29.5, 39, 49, 60, 78], Redline: 8750,
    Wheelbase: 2.46, SteeringRatio: 13);
var mustang = new DemoCar("NASCAR Cup Series Next Gen Ford Mustang", "stockcars fordmustang2022", TopSpeed: 64,
    PowerPerMass: 380, TractionAccel: 7, LateralGrip: 15, BrakeDecel: 13, GearTopSpeeds: [21, 33, 45, 56, 66],
    Redline: 9200, Wheelbase: 2.79, SteeringRatio: 12);

var today = DateTime.Today;
DateTime At(int daysAgo, int hour, int minute) => today.AddDays(-daysAgo).AddHours(hour).AddMinutes(minute).ToUniversalTime();

var plans = new SessionPlan[]
{
    new(gallatin, mx5, SessionType.Practice, At(18, 19, 5), 2041, "C 3.12",
    [
        new StintPlan { FlyingLaps = 8, PaceStart = 0.93, PaceEnd = 0.965, Scatter = 0.016, WeakCorner = 6, Seed = 11,
            Events = [new LapEvent(4, 6, EventKind.OffTrack), new LapEvent(7, 9, EventKind.Spin, Incidents: 2)] },
        new StintPlan { FlyingLaps = 7, PaceStart = 0.955, PaceEnd = 0.972, Scatter = 0.014, WeakCorner = 6, Seed = 12 }
    ]),
    new(gallatin, mx5, SessionType.Practice, At(16, 20, 30), 2041, "C 3.12",
    [
        new StintPlan { FlyingLaps = 14, PaceStart = 0.96, PaceEnd = 0.982, Scatter = 0.011, WeakCorner = 6, WeakPenalty = 0.02, Seed = 21,
            Events = [new LapEvent(9, 0, EventKind.OffTrack, Incidents: 1)] }
    ]),
    new(gallatin, mx5, SessionType.Qualifying, At(15, 18, 45), 2063, "C 3.30",
    [
        new StintPlan { FlyingLaps = 3, PaceStart = 0.984, PaceEnd = 0.99, Scatter = 0.006, WeakCorner = 6, WeakPenalty = 0.012, Seed = 31 }
    ]),
    new(gallatin, mx5, SessionType.Race, At(15, 19, 2), 2063, "C 3.30",
    [
        new StintPlan { FlyingLaps = 12, StandingStart = true, PaceStart = 0.97, PaceEnd = 0.982, Scatter = 0.01,
            WeakCorner = 6, WeakPenalty = 0.015, Seed = 41,
            Events = [new LapEvent(1, 0, EventKind.HeldUp), new LapEvent(2, 4, EventKind.HeldUp), new LapEvent(6, 2, EventKind.Spin, Incidents: 4)] }
    ]),
    new(cumberland, porsche, SessionType.Practice, At(9, 21, 10), 2087, "B 1.85",
    [
        new StintPlan { FlyingLaps = 12, PaceStart = 0.92, PaceEnd = 0.975, Scatter = 0.015, WeakCorner = 0, Seed = 51,
            Events = [new LapEvent(5, 5, EventKind.Spin), new LapEvent(10, 8, EventKind.OffTrack)] }
    ]),
    new(cumberland, porsche, SessionType.Practice, At(8, 20, 0), 2087, "B 1.85",
    [
        new StintPlan { FlyingLaps = 10, PaceStart = 0.965, PaceEnd = 0.985, Scatter = 0.01, WeakCorner = 0, WeakPenalty = 0.015, Seed = 61 }
    ]),
    new(sumner, mustang, SessionType.Practice, At(4, 19, 40), 2105, "B 2.40",
    [
        new StintPlan { FlyingLaps = 18, PaceStart = 0.95, PaceEnd = 0.985, Scatter = 0.008, Seed = 71,
            Events = [new LapEvent(12, 1, EventKind.OffTrack, Incidents: 1)] },
        new StintPlan { FlyingLaps = 10, PaceStart = 0.975, PaceEnd = 0.988, Scatter = 0.007, Seed = 72 }
    ]),
    new(gallatin, porsche, SessionType.Practice, At(2, 20, 15), 2105, "B 2.40",
    [
        new StintPlan { FlyingLaps = 8, PaceStart = 0.94, PaceEnd = 0.975, Scatter = 0.013, WeakCorner = 6, Seed = 81 }
    ]),
};

var root = new PitwallDataRoot(output);
root.EnsureSchema();
var sessions = new SessionRepository(root);
var lapRepo = new LapRepository(root);
var notes = new AnnotationRepository(root);

var saved = new List<(SessionPlan Plan, Lap Lap)>();
foreach (var plan in plans)
{
    var session = Record(root, sessions, lapRepo, plan, "Demo Driver", out var laps);
    saved.AddRange(laps.Select(l => (plan, l)));
    var best = laps.Where(l => l.Validity == LapValidity.Valid).MinBy(l => l.LapTimeSeconds);
    Console.WriteLine($"{session.StartedUtc.ToLocalTime():MMM d}  {session.TrackName,-20} {plan.Car.Name,-40} {session.Type,-11} " +
                      $"{laps.Count,3} laps  best {(best is null ? "-" : FormatLap(best.LapTimeSeconds))}");
}

// Reference laps, a label or two, and coach notes on the main car/track.
Lap BestOf(DemoTrack track, DemoCar car) => saved
    .Where(s => s.Plan.Track == track && s.Plan.Car == car && s.Lap.Validity == LapValidity.Valid)
    .MinBy(s => s.Lap.LapTimeSeconds).Lap;

var reference = BestOf(gallatin, mx5);
lapRepo.SetReference(reference.Id, true);
lapRepo.SetLabel(reference.Id, "PB - clean lap");
lapRepo.SetReference(BestOf(cumberland, porsche).Id, true);
var brakeTest = saved.First(s => s.Plan == plans[1] && s.Lap.LapNumber == 6 && s.Lap.Validity == LapValidity.Valid).Lap;
lapRepo.SetLabel(brakeTest.Id, "brake test - T1 later");
foreach (var (corner, text) in new[]
{
    (0, "Brake at the 100 board, not the 150"),
    (6, "Hairpin: wait for the rotation, late apex"),
    (10, "Flat from the exit curb onto the straight")
})
{
    notes.Insert(new LapAnnotation
    {
        LapId = reference.Id, LapDistPct = gallatin.CornerPct(corner), Text = text, CreatedUtc = reference.CapturedUtc.AddMinutes(30)
    });
}

// A teammate's lap to try the import flow: recorded in a scratch folder, exported as a .pwtshare.
var scratch = Path.Combine(Path.GetTempPath(), $"pitwall-demo-{Guid.NewGuid():N}");
var shareFile = Path.Combine(output, "Share", "Alex Rivera - Riverside Motor Park.pwtshare");
try
{
    var teammateRoot = new PitwallDataRoot(scratch);
    teammateRoot.EnsureSchema();
    var teammateSessions = new SessionRepository(teammateRoot);
    var teammateLaps = new LapRepository(teammateRoot);
    var teammatePlan = new SessionPlan(gallatin, mx5, SessionType.Practice, At(6, 18, 0), 2810, "A 2.71",
    [
        new StintPlan { FlyingLaps = 5, PaceStart = 0.985, PaceEnd = 0.994, Scatter = 0.006, WeakCorner = 0, WeakPenalty = 0.012, Seed = 91 }
    ]);
    var teammateSession = Record(teammateRoot, teammateSessions, teammateLaps, teammatePlan, "Alex Rivera", out var laps);
    var fastest = laps.Where(l => l.Validity == LapValidity.Valid).MinBy(l => l.LapTimeSeconds)!;
    Directory.CreateDirectory(Path.GetDirectoryName(shareFile)!);
    await new LapShareService(teammateRoot, teammateSessions, teammateLaps).ExportAsync(shareFile, fastest, teammateSession);
    Console.WriteLine($"Teammate lap {FormatLap(fastest.LapTimeSeconds)} -> {shareFile}");
}
finally
{
    SqliteConnection.ClearAllPools();
    if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
}

Console.WriteLine();
Console.WriteLine($"{saved.Count} laps: " + string.Join(", ", saved.GroupBy(s => s.Lap.Validity).OrderBy(g => g.Key)
    .Select(g => $"{g.Count()} {g.Key}")));
Console.WriteLine($"Demo data written to {output}");
return 0;

static Session Record(PitwallDataRoot root, SessionRepository sessions, LapRepository lapRepo, SessionPlan plan,
    string driver, out List<Lap> laps)
{
    var track = plan.Track;
    var session = new Session
    {
        StartedUtc = plan.Started,
        TrackName = track.Name,
        TrackConfig = track.Config,
        TrackLengthMeters = (float)track.Length,
        CarName = plan.Car.Name,
        CarPath = plan.Car.Path,
        Type = plan.Type,
        DriverName = driver,
        DriverIRating = plan.IRating,
        DriverLicense = plan.License
    };
    sessions.Insert(session);

    var state = new SessionState();
    var t0 = state.Time;
    var tracker = new LapTracker { SectorStarts = track.SectorStarts };
    var result = new List<Lap>();
    void Save(CompletedLap completed) => result.Add(SaveLap(root, lapRepo, session, completed,
        plan.Started.AddSeconds(completed.Samples[^1].SessionTime - t0)));

    for (var s = 0; s < plan.Stints.Length; s++)
    {
        var stint = plan.Stints[s];
        var ticks = stint.StandingStart
            ? StintSimulator.Wait(track, state, stint.GridPct, 6, inPitBox: false)
            : StintSimulator.Wait(track, state, track.BoxPct, s == 0 ? 8 : 75, inPitBox: true);
        foreach (var tick in ticks.Concat(StintSimulator.Run(track, plan.Car, stint, state))
                     .Concat(StintSimulator.Wait(track, state, track.BoxPct, 4, inPitBox: true)))
        {
            if (tracker.Process(tick) is { } lap) Save(lap);
        }
    }
    if (tracker.Flush() is { } last) Save(last);
    sessions.UpdateEndTime(session.Id, plan.Started.AddSeconds(state.Time - t0));
    laps = result;
    return session;
}

// Mirrors TelemetryCaptureService.SaveLap, with the capture time taken from the simulated clock.
static Lap SaveLap(PitwallDataRoot root, LapRepository laps, Session session, CompletedLap completed, DateTime capturedUtc)
{
    var samples = completed.Samples;
    var blobName = $"session_{session.Id}_lap_{completed.LapNumber}_{Guid.NewGuid():N}.pwtb";
    var lap = new Lap
    {
        SessionId = session.Id,
        LapNumber = completed.LapNumber,
        LapTimeSeconds = completed.LapTimeSeconds,
        Validity = completed.Validity,
        CapturedUtc = capturedUtc,
        SampleCount = samples.Length,
        AvgSpeedMps = samples.Average(x => x.Speed),
        MaxSpeedMps = samples.Max(x => x.Speed),
        BlobPath = Path.Combine("laps", blobName),
        SectorTimes = completed.SectorTimes
    };
    LapBlobCodec.WriteAsync(Path.Combine(root.BlobsPath, blobName), samples).GetAwaiter().GetResult();
    laps.Insert(lap);
    return lap;
}

static string FormatLap(float seconds) =>
    $"{(int)(seconds / 60)}:{seconds % 60:00.000}";

internal sealed record SessionPlan(DemoTrack Track, DemoCar Car, SessionType Type, DateTime Started, int IRating,
    string License, StintPlan[] Stints);
