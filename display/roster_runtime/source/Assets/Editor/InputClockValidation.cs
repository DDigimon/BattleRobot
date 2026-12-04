using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using DGRobotWar.Roster;
using DGRobotWar.RosterPreview;
using UnityEngine;
using UnityEngine.SceneManagement;

// Real blocking prefix I/O plus a concurrent heartbeat. No clock override or
// weakened TTL enters the Player. The old frame-clock reader stops this rotor.
public static class InputClockValidation
{
    [Serializable] sealed class Packet {
        public string robot_id = "minotaur", session_id, round_id = "initial";
        public long selection_revision, round_revision, seq;
        public float forward, turn;
        public long[] weapon_seq;
        public double[] weapon_updated_at;
        public double updated_at, sent_at, valid_until;
        public bool stopped;
    }
    static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
    static void Set(object target, string field, object value) => target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(target, value);
    static void WritePacket(string path, string session, long seq, long weapons, double timestamp, double? expires = null)
    {
        var packet = new Packet { session_id = session, seq = seq, forward = seq > 1 ? .25f : 0,
            weapon_seq = new[] { weapons, 0L, 0L, 0L }, weapon_updated_at = new[] { timestamp, 0d, 0d, 0d },
            updated_at = timestamp, sent_at = timestamp, valid_until = expires ?? timestamp + .5 };
        string temporary = path + ".clock.tmp"; File.WriteAllText(temporary, JsonUtility.ToJson(packet));
        if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
    }
    public static void Verify(RosterPlayerBridge authored, Scene scene, string parent, Action<bool, string> check)
    {
        string folder = Path.Combine(parent, "input-clock"); Directory.CreateDirectory(folder);
        var robots = RuntimeRoster.Load().robots.Select(row => Make(row.id, scene)).ToArray();
        var robot = robots.Single(r => r.Id == "minotaur");
        var node = new GameObject("Clock fixture rotor"); node.transform.SetParent(robot.Root.transform, false);
        robot.Control.Slots[0] = new RosterController.ActionSlot { Node = node.transform, Continuous = true, Amplitude = 1200, Duration = 1.35f };
        robot.InitializeTuning();
        foreach (var row in robots) { row.Battery = new RobotBattery(row, folder, BatteryPolicy.Load()); row.Physics.Battery = row.Battery; }
        var rounds = new RoundCoordinator(robots, folder);
        var root = new GameObject("Clock consumer fixture"); root.SetActive(false); SceneManager.MoveGameObjectToScene(root, scene);
        var bridge = root.AddComponent<RosterPlayerBridge>(); bridge.enabled = false; bridge.Robots = robots; bridge.Arena = authored.Arena;
        Set(bridge, "_active", robot); Set(bridge, "_rounds", rounds); Set(bridge, "_directory", folder);
        var target = GameObject.CreatePrimitive(PrimitiveType.Cube); SceneManager.MoveGameObjectToScene(target, scene);
        var view = root.AddComponent<PhysicsDebugScene>(); view.TargetRoot = target; view.TargetBody = target.AddComponent<Rigidbody>();
        view.Arena = authored.Arena; view.Initialize(folder); view.Select(robot.Physics); bridge.PhysicsScene = view;
        view.RoundScope = rounds; view.Health = new TargetHealthRuntime(view, rounds, folder); view.Health.PollRound();
        robot.Root.SetActive(true); robot.Physics.enabled = true;
        string control = Path.Combine(folder, "minotaur_control.json"), session = Guid.NewGuid().ToString();
        var update = typeof(RosterPlayerBridge).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic);
        WritePacket(control, session, 1, 0, Now()); update.Invoke(bridge, null);
        WritePacket(control, session, 2, 1, Now()); update.Invoke(bridge, null);
        check(robot.Active(0) && robot.Battery.Powered && robot.Counts[0] == 1, "Clock fixture must arm once through the actual Native control reader");
        double beforeWh = robot.Battery.Snapshot().remaining_wh;
        string fifo = Path.Combine(folder, "roster_selection.json");
        using (var process = Process.Start(new ProcessStartInfo("/usr/bin/mkfifo", "\"" + fifo + "\"") { UseShellExecute = false })) {
            process.WaitForExit(); if (process.ExitCode != 0) throw new InvalidOperationException("Could not create isolated clock regression pipe");
        }
        Exception writerError = null;
        var writer = new Thread(() => {
            try {
                Thread.Sleep(350);
                WritePacket(control, session, 3, 1, Now());
                // Finish the earlier ReadSelection only AFTER the new heartbeat
                // is committed, exactly reproducing slow-prefix/new-file ordering.
                // A POSIX writer models the Python backend and avoids Mono's
                // managed FileShare locks on the reader's FIFO handle.
                using (var pipe = Process.Start(new ProcessStartInfo("/usr/bin/tee", "\"" + fifo + "\"") {
                    UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true })) {
                    pipe.StandardInput.Write("{\"robot_id\":\"minotaur\",\"revision\":0,\"updated_at\":1}"); pipe.StandardInput.Close();
                    pipe.StandardOutput.ReadToEnd(); pipe.WaitForExit();
                    if (pipe.ExitCode != 0) throw new InvalidOperationException("POSIX selection writer failed");
                }
            } catch (Exception error) { writerError = error; }
        }) { IsBackground = true };
        var elapsed = Stopwatch.StartNew(); writer.Start();
        update.Invoke(bridge, null);
        if (!writer.Join(3000)) throw new InvalidOperationException("The prefix-I/O fixture was not consumed as a file");
        File.Delete(fifo);
        if (writerError != null) throw new InvalidOperationException("Clock fixture writer failed", writerError);
        bool fresh = (bool)typeof(RosterPlayerBridge).GetField("_fresh", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(bridge);
        check(elapsed.Elapsed.TotalSeconds >= .3 && fresh && robot.Active(0) && robot.Battery.Powered && robot.Drive.y == .25f,
            "A350ms blocked prefix followed by a fresh concurrent heartbeat must not stop the rotor or drive");
        check(robot.Counts[0] == 1 && robot.Battery.Snapshot().remaining_wh == beforeWh,
            "Fresh clock recovery must not replay Q or charge startup again");
        WritePacket(control, session, 4, 1, Now() - .6, Now() + 5); update.Invoke(bridge, null);
        fresh = (bool)typeof(RosterPlayerBridge).GetField("_fresh", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(bridge);
        check(!fresh && !robot.Active(0) && !robot.Battery.Powered, "The unchanged0.5s source-age limit must still stop a genuinely stale heartbeat");
        WritePacket(control, session, 5, 1, Now()); update.Invoke(bridge, null);
        check(robot.Battery.Powered && !robot.Active(0) && robot.Counts[0] == 1 && robot.Battery.Snapshot().remaining_wh == beforeWh,
            "A genuine stale-stop recovery must resume drive without replaying the old weapon event or startup debit");
        WritePacket(control, session, 6, 2, Now()); update.Invoke(bridge, null);
        check(robot.Active(0) && robot.Counts[0] == 2, "A new explicit Q event must rearm the stopped rotor exactly once");
        WritePacket(control, session, 7, 2, Now() + .35); update.Invoke(bridge, null);
        fresh = (bool)typeof(RosterPlayerBridge).GetField("_fresh", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(bridge);
        check(!fresh && !robot.Active(0), "The unchanged0.25s future-time limit must still reject a genuinely future heartbeat");
        WritePacket(control, session, 8, 2, Now(), Now() - .001); update.Invoke(bridge, null);
        fresh = (bool)typeof(RosterPlayerBridge).GetField("_fresh", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(bridge);
        check(!fresh && !robot.Battery.Powered, "An expired valid_until must still fence an otherwise recent packet");
        UnityEngine.Debug.Log("INPUT_CLOCK_REGRESSION_VERIFIED prefix_ms=" + elapsed.Elapsed.TotalMilliseconds);
    }
    static RosterRobot Make(string id, Scene scene)
    {
        var root = new GameObject("Clock " + id); root.SetActive(false); SceneManager.MoveGameObjectToScene(root, scene);
        var body = root.AddComponent<Rigidbody>(); body.useGravity = false;
        var control = root.AddComponent<RosterController>(); control.PollKeyboard = false; control.AllowUnfocusedExternalInput = true; control.PreviewDrive = control.ApplyActionTransforms = false;
        var actor = root.AddComponent<PhysicsActor>(); actor.enabled = false; actor.Body = body;
        actor.Weapons = Array.Empty<PhysicsWeapon>(); actor.Wheels = Array.Empty<PhysicsWheel>(); actor.ChassisProbe = root.AddComponent<PhysicsContactProbe>(); actor.ChassisProbe.Actor = actor;
        var robot = new RosterRobot { Id = id, Root = root, Control = control, Physics = actor, Nodes = Array.Empty<Transform>() };
        actor.Robot = robot; robot.CachePose(); robot.InitializeTuning(); return robot;
    }
}
