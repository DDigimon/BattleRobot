using System;
using System.Globalization;

namespace DGRobotWar.RosterPreview
{
    internal static class WeaponDamageScale
    {
        const string Option = "--weapon-damage-scale";
        static readonly Lazy<double> ProcessScale = new Lazy<double>(() =>
            Parse(Environment.GetCommandLineArgs(), DamagePolicy.Load().weapon_damage_scale));

        internal static double Configured => ProcessScale.Value;

        internal static double Parse(string[] args, double environmentScale)
        {
            double? scale = null;
            for (int index = 0; index < args.Length; index++) {
                string argument = args[index];
                string raw;
                if (argument == Option) raw = index + 1 < args.Length ? args[++index] : "";
                else if (argument.StartsWith(Option + "=", StringComparison.Ordinal)) raw = argument.Substring(Option.Length + 1);
                else continue;

                if (scale.HasValue || !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                    || !double.IsFinite(value) || value <= 0 || value > 1)
                    throw new ArgumentException("Provide --weapon-damage-scale once with a number in (0, 1], or omit it to use the environment setting.");
                scale = value;
            }
            return scale ?? environmentScale;
        }
    }
}
