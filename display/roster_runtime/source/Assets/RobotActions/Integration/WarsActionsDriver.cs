using System;
using DGRobotWar.RosterPreview;
using UnityEngine;

namespace DGRobotWar.Actions
{
    [DefaultExecutionOrder(200)]
    [DisallowMultipleComponent]
    public sealed class WarsActionsDriver : MonoBehaviour
    {
        public WarsBattleRuntime Runtime;
        public RobotBrain Brain { get; private set; }
        WarsCombatPort _port;
        string _identity, _error;
        bool _wasControlling, _everStarted;

        void Update()
        {
            if (Runtime == null) return;
            string identity = Runtime.MatchId + "/" + Runtime.Red?.Id + "/" + Runtime.Algorithm;
            try {
                if (identity != _identity) {
                    Stop(); _identity = identity; _error = null; _everStarted = false;
                    if (_port == null) _port = GetComponent<WarsCombatPort>() ?? gameObject.AddComponent<WarsCombatPort>();
                    _port.Runtime = Runtime;
                    if (Brain == null) Brain = GetComponent<RobotBrain>() ?? gameObject.AddComponent<RobotBrain>();
                    Brain.Port = _port; Brain.ProfileId = Runtime.Red?.Id;
                    Brain.Algorithm = CombatAlgorithms.Parse(Runtime.Algorithm);
                    Brain.StartOnEnable = false; Brain.ManualClock = true;
                }
                bool controlling = Runtime.Started && Runtime.Running && !Runtime.Paused
                    && Runtime.RoundReady && Runtime.CanControl("red");
                if (!controlling) {
                    if (_wasControlling) _port.ClearCommands();
                    _wasControlling = false;
                    Publish(false); return;
                }
                if (!_everStarted && string.IsNullOrEmpty(_error)) {
                    Brain.StartAI(); _everStarted = true;
                }
                // Pausing keeps the same action session and HFSM clock. Native
                // resumes the same battery session; no startup call is replayed.
                if (Brain.Requested) Brain.Step(Time.unscaledDeltaTime);
                else if (_everStarted && string.IsNullOrEmpty(_error))
                    _error = Brain.LastError ?? "Actions controller lost match authority";
                _wasControlling = true;
                Publish(Brain.Running && Brain.Requested);
            } catch (Exception error) {
                _error = error.Message; Stop(); Publish(false);
            }
        }

        void Publish(bool running) => Runtime.SetAiStatus(Runtime.Algorithm, running,
            Brain != null ? Brain.Intent.ToString() : "Idle", Brain != null ? Brain.StatePath : "Uninitialized",
            _error ?? (Brain != null ? Brain.LastError : null) ?? "");

        void Stop()
        {
            if (Brain != null) Brain.StopAI();
            if (_port != null) _port.Release();
            _wasControlling = false;
        }
        void OnDisable() => Stop();
    }
}
