using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Kingmaker;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Stats;
using Kingmaker.Mechanics.Entities;
using Kingmaker.UnitLogic.Buffs;

namespace SyncGuard.Diagnostics
{
    /// <summary>
    /// What the state hash does not cover and the game does not save: the modifiers on a unit's
    /// stats. They are rebuilt from buffs and talents, so two machines can agree on every hashed
    /// byte and still roll against different numbers. The game notices only when a roll comes out
    /// differently. This lists, for the party and for every unit in combat, each stat that has
    /// modifiers (with where each modifier comes from) and each buff, in an order that makes the
    /// host's and the client's lists comparable line by line.
    /// </summary>
    internal static class UnitSheet
    {
        public static string Build()
        {
            var text = new StringBuilder();
            try
            {
                var units = new List<AbstractUnitEntity>();
                foreach (AbstractUnitEntity unit in Game.Instance.State.AllUnits)
                {
                    if (unit != null && unit.IsInGame && (unit.IsInCombat || unit.IsPlayerFaction))
                    {
                        units.Add(unit);
                    }
                }

                units.Sort((a, b) => string.CompareOrdinal(a.UniqueId, b.UniqueId));
                foreach (AbstractUnitEntity unit in units)
                {
                    try
                    {
                        Describe(unit, text);
                    }
                    catch (Exception e)
                    {
                        text.Append("  (could not describe ").Append(unit.UniqueId).Append(": ").Append(e.Message).Append(")\n");
                    }
                }
            }
            catch (Exception e)
            {
                text.Append("  (unit sheet unavailable: ").Append(e.Message).Append(")\n");
            }

            return text.ToString();
        }

        private static void Describe(AbstractUnitEntity unit, StringBuilder text)
        {
            text.Append(unit).Append('\n');
            var lines = new List<string>();
            foreach (ModifiableValue stat in unit.Stats.AllStats)
            {
                var mods = new List<string>();
                foreach (ModifiableValue.Modifier modifier in stat.Modifiers)
                {
                    mods.Add(modifier.ModValue.ToString(CultureInfo.InvariantCulture)
                        + (modifier.ModPercentValue != 0 ? "/" + modifier.ModPercentValue.ToString(CultureInfo.InvariantCulture) + "%" : string.Empty)
                        + " " + modifier.ModDescriptor + " <- " + Source(modifier));
                }

                if (mods.Count == 0 && stat.ModifiedValue == stat.BaseValue)
                {
                    continue;
                }

                mods.Sort(StringComparer.Ordinal);
                lines.Add("  stat " + stat.Type + ": base " + stat.BaseValue.ToString(CultureInfo.InvariantCulture)
                    + ", now " + stat.ModifiedValue.ToString(CultureInfo.InvariantCulture)
                    + (mods.Count > 0 ? " [" + string.Join("; ", mods) + "]" : string.Empty));
            }

            foreach (Buff buff in unit.Buffs)
            {
                lines.Add("  buff " + buff.Blueprint?.name + " rank " + buff.GetRank().ToString(CultureInfo.InvariantCulture)
                    + " active " + buff.IsActive + " from " + (buff.MaybeContext?.MaybeCaster?.UniqueId ?? "-"));
            }

            lines.Sort(StringComparer.Ordinal);
            foreach (string line in lines)
            {
                text.Append(line).Append('\n');
            }
        }

        private static string Source(ModifiableValue.Modifier modifier)
        {
            EntityFact? fact = modifier.SourceFact;
            if (fact != null)
            {
                return fact.Blueprint?.name ?? fact.GetType().Name;
            }

            if (modifier.SourceItem != null)
            {
                return "item " + modifier.SourceItem.Blueprint?.name;
            }

            if (modifier.SourceStat != Kingmaker.EntitySystem.Stats.Base.StatType.Unknown)
            {
                return modifier.SourceComponent ?? modifier.SourceStat.ToString();
            }

            return modifier.SourceComponent ?? "?";
        }
    }
}
