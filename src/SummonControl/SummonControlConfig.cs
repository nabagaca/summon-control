using TerrariaModder.Core.Config;

namespace SummonControl
{
    public class SummonControlConfig : ModConfig
    {
        public override int Version => 1;

        [Client, Label("Enabled"), Description("Master toggle for Summon Control hotkeys and summon replacement behavior.")]
        public bool Enabled { get; set; } = true;

        [Client, Label("Show Messages"), Description("Display chat feedback when saving, unsummoning, or restoring minions.")]
        public bool ShowMessages { get; set; } = true;

        // Alpha temporary: the old replacement toggle is hidden from the config UI.
        // To re-enable it later, uncomment this property and wire it in Mod.LoadConfig.
        // [Client, Label("Prefer Oldest Summon"), Description("When a new minion would replace an existing one, sacrifice the oldest tracked summon first.")]
        // public bool PreferOldestReplacement { get; set; } = true;

        [Client, Label("Debug Logging"), Description("Enable verbose debug logging for summon tracking and restore attempts.")]
        public bool DebugLogging { get; set; } = false;

        [Client, Label("Resummon Delay (ms)"), Description("Delay in milliseconds between resummoning each minion. Set to 0 for instant resummon.")]
        public int ResummonDelayMs { get; set; } = 0;
    }
}