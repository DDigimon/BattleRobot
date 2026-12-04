using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using DGRobotWar.Actions;
using UnityEngine;

namespace DGRobotWar.RosterPreview
{
    [Serializable] public sealed class AssemblyRegistry { public int schema_version; public long revision; public AssemblyRegistryRow[] robots; }
    [Serializable] public class AssemblyRegistryRow { public string robot_id, design_id, publication_sha256; public long design_revision; }
    [Serializable] public sealed class AssemblyAdmissionRow : AssemblyRegistryRow { public bool native_ready; }
    [Serializable] public sealed class AssemblyNativeAck { public int schema_version = 1, pid; public string parts_revision; public long registry_revision; public double updated_at; public AssemblyNativeRow[] robots; }
    [Serializable] public sealed class AssemblyNativeRow { public string robot_id, publication_sha256, state, error; }
    [Serializable] public sealed class AssemblyAdmissionGuard { public int schema_version = 2; public AssemblyAdmissionRow[] robots = Array.Empty<AssemblyAdmissionRow>(); public AssemblyMemberSet[] member_sets = Array.Empty<AssemblyMemberSet>(); }
    [Serializable] public sealed class AssemblyMemberSet { public string[] ids; }
    public sealed class AssemblyRuntimeRegistry
    {
        static readonly Dictionary<string, DamageRule[]> Damage = new Dictionary<string, DamageRule[]>();
        static readonly HashSet<string> Trusted = new HashSet<string>();
        static readonly HashSet<string> Authorized = new HashSet<string>();
        static readonly HashSet<string> SeenBefore = new HashSet<string>();
        public static DamageRule FindDamage(string id, int slot) => Damage.TryGetValue(id, out var rules) ? rules.FirstOrDefault(r => r.slot == slot) : null;
        public static bool ValidRobotId(string id) => id != null && Regex.IsMatch(id, "^custom_[0-9a-f]{32}_v[1-9][0-9]*$");
        public static bool Digest(string value) => value != null && Regex.IsMatch(value, "^[0-9a-f]{64}$");
        public static string Hash(string path) { using (var sha = SHA256.Create()) return string.Concat(sha.ComputeHash(File.ReadAllBytes(path)).Select(b => b.ToString("x2"))); }
        static string Fingerprint(IEnumerable<string> ids) => string.Join("|", ids.OrderBy(i => i, StringComparer.Ordinal));
        public static bool TrustedPrevious(string[] ids) => ids != null && Trusted.Contains(Fingerprint(ids));
        public static bool GuardExpansion(string[] oldIds, string[] newIds) => oldIds != null && newIds != null
            && oldIds.Distinct().Count() == oldIds.Length && oldIds.All(newIds.Contains)
            && newIds.Except(oldIds).All(Authorized.Contains) && TrustedPrevious(oldIds);
        public static bool RequiresExisting(string id) => ValidRobotId(id) && SeenBefore.Contains(id);
        readonly RosterPlayerBridge _bridge;
        readonly string _directory, _root, _guardPath;
        readonly Dictionary<string, AssemblyNativeRow> _status = new Dictionary<string, AssemblyNativeRow>();
        readonly Dictionary<string, RosterRobot> _pendingRed = new Dictionary<string, RosterRobot>();
        readonly Dictionary<string, RosterRobot> _models = new Dictionary<string, RosterRobot>();
        AssemblyRuntimeFactory _factory; AssemblyAdmissionGuard _guard;
        long _revision = -1; double _nextPoll, _nextPublish;
        string _body, _partsRevision = "";
        public AssemblyRuntimeRegistry(RosterPlayerBridge bridge, string directory) {
            _bridge = bridge; _directory = directory; _root = Path.Combine(directory, "custom_robots"); _guardPath = Path.Combine(_root, "native_membership.json");
        }
        public void LoadStartup() {
            if (!File.Exists(Path.Combine(_root, "registry.json"))) return;
            ReadGuard(); foreach (var row in ReadRegistry().robots) TryLoad(row, true);
        }
        void EnsureFactory() { if (_factory == null) _factory = new AssemblyRuntimeFactory(Directory.GetParent(_directory).FullName); }
        void ReadGuard() {
            _guard = File.Exists(_guardPath) ? JsonUtility.FromJson<AssemblyAdmissionGuard>(File.ReadAllText(_guardPath)) : new AssemblyAdmissionGuard();
            if (_guard == null || (_guard.schema_version != 1 && _guard.schema_version != 2) || _guard.robots == null || _guard.member_sets == null) throw new InvalidDataException("Invalid custom admission guard");
            foreach (var row in _guard.robots) {
                if (!ValidRobotId(row.robot_id) || !Digest(row.publication_sha256)) throw new InvalidDataException("Invalid custom admission identity");
                if (_guard.schema_version == 1) row.native_ready = true;
                if (row.native_ready) SeenBefore.Add(row.robot_id);
            }
            _guard.schema_version = 2;
            foreach (var set in _guard.member_sets) if (set.ids != null) Trusted.Add(Fingerprint(set.ids));
            Trusted.Add(Fingerprint(_bridge.Robots.Select(r => r.Id)));
        }
        AssemblyRegistry ReadRegistry() {
            string body = File.ReadAllText(Path.Combine(_root, "registry.json"));
            if (body.Length > 1024 * 1024) throw new InvalidDataException("Custom registry too large");
            var value = JsonUtility.FromJson<AssemblyRegistry>(body);
            if (value == null || value.schema_version != 1 || value.revision < 1 || value.robots == null || value.robots.Length > 512
                || value.robots.Select(r => r.robot_id).Distinct().Count() != value.robots.Length) throw new InvalidDataException("Invalid custom registry");
            foreach (var row in value.robots) if (!ValidRobotId(row.robot_id) || !Guid.TryParseExact(row.design_id, "D", out var id)
                || row.design_revision < 1 || row.robot_id != "custom_" + id.ToString("N") + "_v" + row.design_revision || !Digest(row.publication_sha256)) throw new InvalidDataException("Invalid custom registry publication");
            if (_guard != null && _guard.robots.Any(old => !value.robots.Any(r => r.robot_id == old.robot_id && r.publication_sha256 == old.publication_sha256)))
                throw new InvalidDataException("Custom registry removed or changed an admitted immutable publication");
            _revision = value.revision; _body = body; return value;
        }
        void Admit(AssemblyRegistryRow row) {
            var ids = _bridge.Robots.Select(r => r.Id).ToArray(); Trusted.Add(Fingerprint(ids));
            if (!_guard.member_sets.Any(set => Fingerprint(set.ids) == Fingerprint(ids))) _guard.member_sets = _guard.member_sets.Concat(new[] { new AssemblyMemberSet { ids = ids } }).ToArray();
            var prior = _guard.robots.FirstOrDefault(r => r.robot_id == row.robot_id);
            if (prior != null) { if (prior.publication_sha256 != row.publication_sha256) throw new InvalidDataException("Custom publication changed after admission"); }
            else _guard.robots = _guard.robots.Concat(new[] { new AssemblyAdmissionRow { robot_id = row.robot_id, design_id = row.design_id, design_revision = row.design_revision, publication_sha256 = row.publication_sha256 } }).ToArray();
            Write(_guardPath, _guard);
        }
        void TryLoad(AssemblyRegistryRow row, bool startup) {
            if (_models.ContainsKey(row.robot_id)) return;
            var status = new AssemblyNativeRow { robot_id = row.robot_id, publication_sha256 = row.publication_sha256, state = "error", error = "Registration pending" }; _status[row.robot_id] = status;
            RosterRobot blue = null, red = null;
            try {
                string path = Path.Combine(_root, row.robot_id + ".json");
                if (new FileInfo(path).Length > 1024 * 1024 || Hash(path) != row.publication_sha256) throw new InvalidDataException("Custom publication digest mismatch");
                var artifact = JsonUtility.FromJson<AssemblyArtifact>(File.ReadAllText(path));
                if (artifact.robot_id != row.robot_id || artifact.design_id != row.design_id || artifact.design_revision != row.design_revision) throw new InvalidDataException("Custom artifact identity mismatch");
                _partsRevision = artifact.parts_revision; EnsureFactory();
                var rules = _factory.Validate(artifact); var profile = _factory.Profile(artifact);
                blue = _factory.Build(artifact, _bridge.Arena.BlueSpawn, 10); red = _factory.Build(artifact, _bridge.Arena.RedSpawn, 11);
                Bounds bounds = PhysicsDebugScene.VisibleBounds(blue.Root);
                _bridge.Arena.IncludeOperatingHeight(Mathf.Max(bounds.max.y, bounds.size.magnitude) + .1f);
                Admit(row); Authorized.Add(row.robot_id);
                RuntimeRoster.Load().RegisterCustom(artifact.runtime_entry); Damage.Add(row.robot_id, rules); RobotProfiles.RegisterCustom(profile);
                if (startup) {
                    _bridge.Robots = _bridge.Robots.Concat(new[] { blue }).ToArray();
                    _bridge.Wars.RedRobots = _bridge.Wars.RedRobots.Concat(new[] { red }).ToArray();
                    _pendingRed[row.robot_id] = red;
                } else {
                    _bridge.InitializeActor(blue, RequiresExisting(row.robot_id));
                    _pendingRed[row.robot_id] = red; _models[row.robot_id] = blue;
                    FinishHot(row, blue, red);
                }
                _models[row.robot_id] = blue; status.state = "pending"; status.error = "";
            } catch (Exception error) {
                status.error = error.Message; Debug.LogWarning("Custom registration " + row.robot_id + ": " + error);
                if (!_models.ContainsKey(row.robot_id)) {
                    if (blue != null) Destroy(blue.Root); if (red != null) Destroy(red.Root);
                    RuntimeRoster.Load().RemoveCustom(row.robot_id); Damage.Remove(row.robot_id); RobotProfiles.RemoveCustom(row.robot_id);
                }
            }
        }
        void FinishHot(AssemblyRegistryRow row, RosterRobot blue, RosterRobot red) {
            Admit(row);
            if (!_bridge.Wars.RedRobots.Any(r => r.Id == row.robot_id)) _bridge.Wars.AppendCustomRed(red, RequiresExisting(row.robot_id));
            if (!_bridge.Rounds.Contains(row.robot_id) && !_bridge.Rounds.AppendMembers(new[] { blue })) throw new InvalidDataException("Custom roster membership migration failed");
            if (!_bridge.Robots.Contains(blue)) _bridge.Robots = _bridge.Robots.Concat(new[] { blue }).ToArray();
        }
        public void CompleteStartup() { UpdateStatuses(); Publish(); }
        public void Poll(bool safe) {
            double now = Time.realtimeSinceStartupAsDouble;
            if (safe && now >= _nextPoll) {
                _nextPoll = now + .25;
                try {
                    if (File.Exists(Path.Combine(_root, "registry.json"))) {
                        if (_guard == null) ReadGuard();
                        foreach (var pending in _models.Where(pair => !_bridge.Robots.Contains(pair.Value)).ToArray())
                            FinishHot(_guard.robots.Single(r => r.robot_id == pending.Key), pending.Value, _pendingRed[pending.Key]);
                        string body = File.ReadAllText(Path.Combine(_root, "registry.json"));
                        if (body != _body || _status.Values.Any(s => s.state == "error")) foreach (var row in ReadRegistry().robots) TryLoad(row, false);
                    }
                } catch (Exception error) { Debug.LogWarning("Custom registry rejected: " + error.Message); }
            }
            UpdateStatuses(); if (now >= _nextPublish && _status.Count > 0) { Publish(); _nextPublish = now + .25; }
        }
        void UpdateStatuses() {
            foreach (var pair in _models) {
                var status = _status[pair.Key];
                bool complete = _bridge.Rounds != null && _bridge.Rounds.HasConfirmedRound
                    && _bridge.Robots.Contains(pair.Value) && _bridge.Wars.CustomMembershipReady(pair.Key)
                    && pair.Value.Battery != null && pair.Value.Battery.DurableRound(_bridge.Rounds.CompletedRevision, _bridge.Rounds.CompletedId, true);
                if (complete) {
                    var admission = _guard.robots.Single(r => r.robot_id == pair.Key);
                    if (!admission.native_ready) {
                        admission.native_ready = true;
                        try { Write(_guardPath, _guard); SeenBefore.Add(pair.Key); }
                        catch (Exception error) { admission.native_ready = false; status.state = "error"; status.error = "Custom ready guard could not persist: " + error.Message; continue; }
                    }
                    status.state = "ready"; status.error = "";
                }
                else if (status.state != "error") { status.state = "pending"; status.error = "Native round membership is not confirmed"; }
            }
        }
        void Publish() {
            if (_factory == null && _status.Count == 0) return;
            try { Write(Path.Combine(_root, "native.json"), new AssemblyNativeAck { pid = System.Diagnostics.Process.GetCurrentProcess().Id,
                parts_revision = _factory != null ? _factory.Meta.parts_revision : _partsRevision, registry_revision = _revision, robots = _status.Values.ToArray(), updated_at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d }); }
            catch (Exception error) { Debug.LogWarning("Custom acknowledgement failed: " + error.Message); }
        }
        static void Destroy(GameObject target) { if (Application.isPlaying) UnityEngine.Object.Destroy(target); else UnityEngine.Object.DestroyImmediate(target); }
        public static void Write<T>(string path, T value) {
            Directory.CreateDirectory(Path.GetDirectoryName(path)); byte[] body = Encoding.UTF8.GetBytes(JsonUtility.ToJson(value)); string temporary = path + ".native.tmp";
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None)) { stream.Write(body, 0, body.Length); stream.Flush(true); }
            if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
        }
    }
}
