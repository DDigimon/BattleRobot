using UnityEngine;

namespace DGRobotWar.Chaos2
{
    /// <summary>A weapon slot target. Returning false rejects an input without queuing it.</summary>
    public abstract class RobotWeaponAction : MonoBehaviour
    {
        public abstract bool IsBusy { get; }

        /// <summary>Start one action if available. Implementations must not queue requests.</summary>
        public abstract bool TryActivate();
    }
}
