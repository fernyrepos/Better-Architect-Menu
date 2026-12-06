using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace BetterArchitect
{
    // How a category's designators are split into labelled sections in the grid.
    // Saved per category as its int value (see BetterArchitectSettings.groupModePerCategory).
    public enum GroupMode
    {
        None = 0,
        TechLevel = 1,
        Considered = 2, // Floors only, and only when Royalty is active
        Mod = 3,
    }

    // One labelled section of the grouped grid.
    internal class DesignatorGroup
    {
        public string Label;
        public Color Color = Color.white;
        public List<Designator> Items = new List<Designator>();
    }
}
