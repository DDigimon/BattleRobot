using System;

namespace DGRobotWar.Actions
{
    public enum CombatAlgorithm { Hybrid, Goap, Hfsm }

    public static class CombatAlgorithms
    {
        public static CombatAlgorithm Parse(string value)
        {
            switch (value) {
                case "hybrid": return CombatAlgorithm.Hybrid;
                case "goap": return CombatAlgorithm.Goap;
                case "hfsm": return CombatAlgorithm.Hfsm;
                default: throw new ArgumentException("Unknown WARS actions algorithm: " + value);
            }
        }
    }
}
