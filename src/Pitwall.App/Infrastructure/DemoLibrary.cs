using System.IO;
using Pitwall.Core.Capture;
using Pitwall.Core.Models;
using Pitwall.DemoData;
using Pitwall.Storage;
using Pitwall.Telemetry;
using static Pitwall.DemoData.Segment;

namespace Pitwall.App.Infrastructure;

public static class DemoLibrary
{
    public static void Seed(PitwallDataRoot root)
    {
        if (root.Counts().Sessions != 0) return;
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
        var mx5 = new DemoCar("Global Mazda MX-5 Cup", "mx5 mx52016", TopSpeed: 56, PowerPerMass: 105, TractionAccel: 6.5,
            LateralGrip: 12.5, BrakeDecel: 11, GearTopSpeeds: [14.5, 22.5, 31, 39.5, 48, 57], Redline: 7200,
            Wheelbase: 2.31, SteeringRatio: 15);
        var session = new Session { TrackName = gallatin.Name, TrackConfig = gallatin.Config, CarPath = mx5.Path,
            CarName = mx5.Name, DriverName = "Practice driver", TrackLengthMeters = (float)gallatin.Length,
            StartedUtc = DateTime.UtcNow.AddMinutes(-12), EndedUtc = DateTime.UtcNow, Type = SessionType.Practice };
        new SessionRepository(root).Insert(session);
        var laps = new LapRepository(root);
        var tracker = new LapTracker { SectorStarts = gallatin.SectorStarts };
        var plan = new StintPlan { Seed = 25, FlyingLaps = 6, WeakCorner = 6, PaceStart = .89, PaceEnd = .99 };
        int frame = 0;
        foreach (var tick in StintSimulator.Run(gallatin, mx5, plan, new SessionState()))
        {
            if (tracker.Process(tick with { Fuel = 25f-frame*.00025f, TrackC = 31, AirC = 24, Frame = frame++ }) is not { } lap) continue;
            var stored = TelemetryCaptureService.SaveLap(root,laps,session,lap);
            using var db = root.OpenConnection();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE laps SET details=$d WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", stored.Id);
            cmd.Parameters.AddWithValue("$d",System.Text.Json.JsonSerializer.Serialize(lap.Details with { Source=TimingSource.Demo }));
            cmd.ExecuteNonQuery();
        }
    }
}
