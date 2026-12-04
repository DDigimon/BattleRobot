using System;
using UnityEngine;

namespace DGRobotWar.Chaos2
{
    /// <summary>
    /// Arrow-key drive commands and four weapon slots. Does not move a Transform
    /// or apply forces; a visual driver or physics controller consumes DriveCommand.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class RobotKeyboardController : MonoBehaviour
    {
        public const int MaximumWeapons = 4;

        [Tooltip("Poll the legacy Input Manager. Disable this when submitting input from another adapter.")]
        public bool PollKeyboard = true;

        [Tooltip("Only for an external adapter with its own focus/lease protection; has no effect while PollKeyboard is true.")]
        public bool AllowUnfocusedExternalInput = false;

        [Tooltip("Weapon slots 1-4, bound to Q, W, E, R respectively. Empty slots do nothing.")]
        public RobotWeaponAction[] Weapons = new RobotWeaponAction[MaximumWeapons];

        /// <summary>X: turn right; Y: move forward. Each axis is in [-1, 1].</summary>
        public Vector2 DriveCommand { get; private set; }

        public event Action<Vector2> DriveChanged;

        private static readonly KeyCode[] WeaponKeys =
        {
            KeyCode.Q, KeyCode.W, KeyCode.E, KeyCode.R
        };

        private readonly bool[] waitForWeaponRelease = new bool[MaximumWeapons];
        private bool hasFocus;
        private bool applicationPaused;
        private bool wasPollingKeyboard;
#if !ENABLE_LEGACY_INPUT_MANAGER && UNITY_2019_3_OR_NEWER
        private bool warnedAboutInputBackend;
#endif

        private void OnEnable()
        {
            hasFocus = Application.isFocused;
            wasPollingKeyboard = PollKeyboard;
            RequireWeaponRelease();
            PublishDrive(Vector2.zero);
        }

        private void Update()
        {
            if (wasPollingKeyboard && !PollKeyboard)
            {
                PublishDrive(Vector2.zero);
                RequireWeaponRelease();
            }
            wasPollingKeyboard = PollKeyboard;

            if (!PollKeyboard || !hasFocus || applicationPaused)
                return;

#if ENABLE_LEGACY_INPUT_MANAGER || !UNITY_2019_3_OR_NEWER
            SubmitDrive(CalculateDrive(
                Input.GetKey(KeyCode.UpArrow), Input.GetKey(KeyCode.DownArrow),
                Input.GetKey(KeyCode.LeftArrow), Input.GetKey(KeyCode.RightArrow)));

            for (int slot = 0; slot < MaximumWeapons; slot++)
            {
                KeyCode key = WeaponKeys[slot];
                if (!Input.GetKey(key))
                {
                    waitForWeaponRelease[slot] = false;
                    continue;
                }

                if (!waitForWeaponRelease[slot] && Input.GetKeyDown(key))
                {
                    // Even a rejected/busy action consumes this press. Holding the
                    // key can never queue another action or retry when it finishes.
                    waitForWeaponRelease[slot] = true;
                    TriggerWeapon(slot);
                }
            }
#else
            if (!warnedAboutInputBackend)
            {
                warnedAboutInputBackend = true;
                PublishDrive(Vector2.zero);
                Debug.LogWarning(
                    "Chaos2 keyboard polling requires Input Manager or Both in Active Input Handling. " +
                    "For the new Input System, disable PollKeyboard and call SubmitDrive / TriggerWeapon from your adapter.",
                    this);
            }
#endif
        }

        /// <summary>
        /// Accept drive input from a later Unity input/physics adapter. Disable
        /// PollKeyboard to keep keyboard polling from replacing external commands.
        /// </summary>
        public void SubmitDrive(Vector2 command)
        {
            if (!isActiveAndEnabled || (!hasFocus && (PollKeyboard || !AllowUnfocusedExternalInput)) || applicationPaused)
            {
                PublishDrive(Vector2.zero);
                return;
            }

            command.x = FiniteClamp(command.x);
            command.y = FiniteClamp(command.y);
            PublishDrive(command);
        }

        /// <summary>
        /// Try a zero-based slot (0=Q, 1=W, 2=E, 3=R). Empty and busy slots
        /// return false; no activation request is retained for a later frame.
        /// </summary>
        public bool TriggerWeapon(int zeroBasedSlot)
        {
            if (!isActiveAndEnabled || (!hasFocus && (PollKeyboard || !AllowUnfocusedExternalInput)) || applicationPaused ||
                zeroBasedSlot < 0 || zeroBasedSlot >= MaximumWeapons ||
                Weapons == null || zeroBasedSlot >= Weapons.Length)
                return false;

            RobotWeaponAction weapon = Weapons[zeroBasedSlot];
            if (weapon == null || !weapon.isActiveAndEnabled || weapon.IsBusy)
                return false;

            return weapon.TryActivate();
        }

        /// <summary>Independent axes allow driving and turning together.</summary>
        public static Vector2 CalculateDrive(bool up, bool down, bool left, bool right)
        {
            return new Vector2((right ? 1f : 0f) - (left ? 1f : 0f),
                               (up ? 1f : 0f) - (down ? 1f : 0f));
        }

        private static float FiniteClamp(float value)
        {
            return float.IsNaN(value) || float.IsInfinity(value)
                ? 0f : Mathf.Clamp(value, -1f, 1f);
        }

        private void PublishDrive(Vector2 command)
        {
            if (DriveCommand.x == command.x && DriveCommand.y == command.y)
                return;

            DriveCommand = command;
            Action<Vector2> callback = DriveChanged;
            if (callback != null)
                callback(command);
        }

        private void RequireWeaponRelease()
        {
            for (int slot = 0; slot < MaximumWeapons; slot++)
                waitForWeaponRelease[slot] = true;
        }

        private void OnApplicationFocus(bool focused)
        {
            hasFocus = focused;
            PublishDrive(Vector2.zero);
            RequireWeaponRelease();
        }

        private void OnApplicationPause(bool paused)
        {
            applicationPaused = paused;
            PublishDrive(Vector2.zero);
            RequireWeaponRelease();
        }

        private void OnDisable()
        {
            PublishDrive(Vector2.zero);
            RequireWeaponRelease();
        }

        private void OnValidate()
        {
            if (Weapons == null)
                Weapons = new RobotWeaponAction[MaximumWeapons];
            else if (Weapons.Length != MaximumWeapons)
                Array.Resize(ref Weapons, MaximumWeapons);
        }
    }
}
