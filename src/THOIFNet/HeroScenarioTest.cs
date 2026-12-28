#if THOIFNET_TEST
using System;
using System.Collections.Generic;
using System.Linq;

namespace THOIFNet;

// These choices never change ordinary gameplay. The driver supplies live rows,
// while CI replays the small set of identifiers recorded in the native tests.
internal static class HeroScenarioTest
{
    internal static int NextEncounter(int task, IEnumerable<IReadOnlyCollection<int>> exclusions, ISet<int> used)
    {
        // Prefer the most restricted event while its task is available. Keep native order for ties.
        int row = 0, choice = -1, restrictions = -1;
        foreach (var excluded in exclusions)
        {
            if (!used.Contains(row) && excluded.Count > restrictions && !excluded.Contains(task))
            {
                choice = row;
                restrictions = excluded.Count;
            }
            row++;
        }
        return choice;
    }

    internal static bool CatalogComplete(bool heat, IEnumerable<int> ids, IReadOnlyCollection<int> passed,
        IReadOnlyCollection<int> empty, int skipped)
    {
        if (skipped != 0 || passed.Count == 0 || empty.Any(id => !heat || id != 0)) return false;
        var results = new HashSet<int>(passed.Concat(empty));
        return results.Count == passed.Count + empty.Count && results.SetEquals(ids);
    }

    internal readonly struct EffectSet
    {
        private readonly int group, choices;
        internal readonly int HeatIndex, CurseIndex, ContractOwner, Count;

        internal EffectSet(int set, int heatRows, int curses, int aromas)
        {
            if (set < 0 || heatRows < 1 || curses < 1 || aromas < 2)
                throw new ArgumentOutOfRangeException(nameof(set), "Effect set needs heat, curse and two aroma choices");
            group = set / 2;
            HeatIndex = group % heatRows;
            CurseIndex = group % curses;
            ContractOwner = set % 2 + 1;
            choices = aromas;
            Count = Math.Min(6, choices);
        }

        internal (int Owner, int Slot, int Choice) Aroma(int index)
        {
            if (index < 0 || index >= Count) throw new ArgumentOutOfRangeException(nameof(index));
            int owner = index % 2 == 0 ? ContractOwner : 3 - ContractOwner;
            return (owner, index / 2, (int)(((long)group * Count + index) % choices));
        }
    }
}
#endif
