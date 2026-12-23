using System;
using System.Collections.Generic;

namespace F16RealismMod
{
    // Slots 0/1 belong to Viper Shield and 2/3 to the ALQ-184. One planner per
    // cockpit; all scratch space is reused regardless of the number of contacts.
    internal sealed class ViperChannelPlan
    {
        internal const int PairSize = 2;
        internal const int ChannelCount = 2 * PairSize;
        internal const int Onboard = 0b0011;
        internal const int External = 0b1100;

        private readonly int[] targets = new int[ChannelCount];
        private readonly int[] queue = new int[ChannelCount];
        private readonly int[] parent = new int[ChannelCount];

        // Returns indices into the descending threat list. A reserved or idle slot
        // has no automatic assignment. The result is valid until the next refresh.
        internal int[] Schedule(List<ViperThreat> ranked, int available)
        {
            for (int i = 0; i < targets.Length; i++) targets[i] = -1;
            if (available == 0) return targets;

            // Preserve every still-valid assignment before considering new arrivals.
            for (int i = 0; i < ranked.Count; i++)
            {
                var track = ranked[i];
                if (track.ActiveSlot >= 0 && (available & track.EligibleSlots & (1 << track.ActiveSlot)) != 0)
                    targets[track.ActiveSlot] = i;
            }

            for (int i = 0; i < ranked.Count; i++)
            {
                if ((ranked[i].EligibleSlots & available) == 0 || Array.IndexOf(targets, i) >= 0) continue;
                int slot = FindRoute(ranked, i, available);
                if (slot < 0) continue;

                // Walk back from the free slot, moving each incumbent exactly once.
                while (parent[slot] >= 0)
                {
                    targets[slot] = targets[parent[slot]];
                    slot = parent[slot];
                }
                targets[slot] = i;
            }
            return targets;
        }

        private int FindRoute(List<ViperThreat> ranked, int incoming, int available)
        {
            // Search direct slots first, then slots reachable by handing off a
            // compatible contact. A handoff keeps the contact covered, so the
            // assignment hold applies only when an emitter would actually be lost.
            int tail = 0;
            int replace = -1;
            var challenger = ranked[incoming];
            for (int head = -1; head < tail; head++)
            {
                int from = head < 0 ? -1 : queue[head];
                int moving = from < 0 ? incoming : targets[from];
                int choices = available & ranked[moving].EligibleSlots;
                for (int slot = 0; slot < ChannelCount; slot++)
                {
                    int bit = 1 << slot;
                    if ((choices & bit) == 0) continue;
                    available &= ~bit;
                    parent[slot] = from;
                    int existing = targets[slot];
                    if (existing < 0) return slot;
                    queue[tail++] = slot;

                    // If no free route exists, displace only the lowest-ranked
                    // reachable incumbent whose lock and dwell rules allow it.
                    if (existing <= incoming || (replace >= 0 && existing <= targets[replace])) continue;
                    var held = ranked[existing];
                    if (!ViperShieldLogic.ShouldHoldCurrentTarget(true, held.IsLocked, held.Score,
                        challenger.IsLocked, challenger.Score, held.HeldSeconds))
                        replace = slot;
                }
            }
            return replace;
        }
    }
}
