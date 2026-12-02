using BepInEx.Configuration;

namespace AL_FluidContinuity;

// Configuration Manager reads these optional fields by name.
internal sealed class ConfigurationManagerAttributes
{
    public string DispName;
    public int? Order;
    public bool? Browsable;
}

internal static class Settings
{
    internal const string General = "01 General";
    internal const string Persistence = "02 Persistence and evaporation";
    internal const string Game = "03 Game emission";
    internal const string Residual = "04 Residual leakage";
    internal const string Variation = "05 Emission variation";
    internal const string Appearance = "06 3D fluid";
    internal const string Flow = "07 Surface trails";
    internal const string Arousal = "08 Arousal and clothing wetness";
    internal const string Clothing = Arousal;
    internal const string Diagnostics = "09 Diagnostics";
    private static readonly string[] Groups = { General, Persistence, Game, Residual, Variation, Appearance, Flow, Arousal, Diagnostics };
    private static ConfigFile config;
    private static readonly HashSet<ConfigDefinition> existing = new();
    private static readonly Dictionary<int, string> legacySections = new();
    private static int order;
    private static bool autoSave;

    internal static void Configure(ConfigFile file)
    {
        config = file;
        autoSave = config.SaveOnConfigSet;
        config.SaveOnConfigSet = false;
        existing.Clear(); legacySections.Clear(); order = 1000;
        ReadSections();
        try
        {
            Plugin.Enabled = Bind(1, General, "Enabled", true, "Enable plugin",
                "Enable fluid continuity, surface adhesion and the settings below. Changes apply in game. Massage and water-gun effects remain controlled by the game.");
            StaticStains.Show = Bind(8, General, "ShowStaticSemenTextures", false, "Enable native static semen textures", "Enable the game's fixed semen decals on the face, body and clothes. When disabled, skip static-stain contact detection and level updates. Existing records are retained, but contacts while disabled add no new static stains. Dynamic fluid textures remain active.");

            Plugin.Preserve = Bind(2, Persistence, "PreserveUntilTimeChange", true, "Retain surface effects between scenes",
                "Keep static stain records, dynamic fluid textures, skin wetness, clothing wetness and clothing transparency between H scenes, until the in-game time period changes.");
            Plugin.Physics = Bind(2, Persistence, "PreservePhysicalParticles", true, "Retain physical droplets after H",
                "Requires surface retention. Keep existing native droplets when H ends instead of clearing them. They continue moving and expire at their configured lifetime.");
            Plugin.Evaporation = Float(3, Persistence, "EvaporationMultiplier", 0, 0, 20, "Surface evaporation multiplier",
                "Evaporation rate for dynamic surface textures: 1 = game speed, 0 = no evaporation, 0.5 = half speed. Flow and blurring continue. This does not change physical droplet lifetime.");

            Plugin.IncludeGameFlows = Bind(9, Game, "Enabled", true, "Adjust game emission",
                "Apply this group's parameters to vaginal withdrawal, anal withdrawal and direct male emission. When disabled, new emissions use the game's parameters. Camera pour keeps its native emission amount, speed and lifetime.");
            Plugin.GameAmount = Float(9, Game, "AmountMultiplier", .43668124f, 0, 5, "Fluid amount multiplier",
                "Particle count per native emission, relative to its original recipe. 1 = original amount; 0 = no new particles from these emission routes.");
            Plugin.GameSpeed = Float(9, Game, "SpeedMultiplier", 1, .01f, 5, "Launch speed multiplier",
                "Multiply the original launch speed. Emission variation is applied afterwards.");
            Plugin.GameLifetime = Float(9, Game, "LifetimeSeconds", 0, 0, 600, "Droplet lifetime (seconds)",
                "Lifetime of new game-emission droplets while airborne or attached to a character. 0 = no timed expiry. Settled floor fluid uses its separate floor lifetime. Particle limits and scene cleanup still apply.");
            Plugin.GameMaxParticles = Bind(9, Game, "MaxParticlesPerOutlet", 201, "Maximum particles per outlet",
                "Maximum live game-emission particles per character and outlet, including attached and settled particles. Direct male emission shares the receiving character's vaginal group. Excess particles are removed individually, oldest first. Applies immediately.", new AcceptableValueRange<int>(1, 20000));
            Plugin.GameOffsetX = Float(9, Game, "LocalOffsetX", 0, -.2f, .2f, "Launch offset X (meters)", "Local X offset from the native emission anchor.");
            Plugin.GameOffsetY = Float(9, Game, "LocalOffsetY", 0, -.2f, .2f, "Launch offset Y (meters)", "Local Y offset from the native emission anchor.");
            Plugin.GameOffsetZ = Float(9, Game, "LocalOffsetZ", 0, -.2f, .2f, "Launch offset Z (meters)", "Local Z offset from the native emission anchor.");

            Plugin.Leak = Bind(4, Residual, "Enabled", true, "Enable residual leakage",
                "Check each vaginal and anal outlet at random intervals. A successful check emits native droplets and applies the configured clothing wetness and transparency.");
            Plugin.LeakMin = Float(4, Residual, "IntervalMinSeconds", 5, .1f, 3600, "Minimum check interval (seconds)", "Shortest interval between leakage checks, measured in running game time.");
            Plugin.LeakMax = Float(4, Residual, "IntervalMaxSeconds", 50.26026f, .1f, 3600, "Maximum check interval (seconds)", "Longest interval between leakage checks. Reversed minimum and maximum values are automatically swapped.");
            Plugin.LeakChance = Float(4, Residual, "Chance", .6f, 0, 1, "Chance per check", "Probability of leakage at each check: 0 = never, 1 = always. The pregnancy link can scale this further.");
            Plugin.ScaleByPregnancyResidual = Bind(4, Residual, "ScaleByPregnancyResidual", true, "Link vaginal leakage to pregnancy residual",
                "Use the character's current residual fraction (0 to 1), including after loading a save. Each leakage emits native recipe count x Fluid amount multiplier x residual fraction, rounded to whole particles (minimum one for a positive emission). Chance per check is also multiplied by the fraction; zero residual emits nothing. Anal leakage uses this period's recorded events. Without the link, vaginal leakage also uses recorded events.");
            Plugin.NativeAmount = Float(4, Residual, "NativeFlowAmountMultiplier", .30567688f, 0, 5, "Fluid amount multiplier", "Particle count per leakage batch relative to the native withdrawal recipe. A 200-particle recipe at 0.25 emits 50 particles. 0 disables new leakage particles.");
            Plugin.NativeSpeed = Float(4, Residual, "NativeFlowSpeedMultiplier", 1, .01f, 5, "Launch speed multiplier", "Multiply the native withdrawal recipe's launch speed. Emission variation is applied afterwards.");
            Plugin.NativeMaxParticles = Bind(4, Residual, "NativeFlowMaxParticlesPerOutlet", 81, "Maximum particles per outlet", "Maximum live leakage particles for each outlet, including airborne, attached and settled particles. Excess particles are removed individually, oldest first. Applies immediately.", new AcceptableValueRange<int>(1, 20000));
            Plugin.ShareLeakageLimit = Bind(4, Residual, "ShareLimitAcrossCharacters", true, "Share leakage limits across characters", "When enabled, all characters share one limit for vaginal leakage and another for anal leakage. When disabled, each character has their own limit for each outlet. Applies to existing particles immediately.");
            Plugin.DripLifetime = Float(4, Residual, "PhysicalLifetimeSeconds", 0, 0, 600, "Droplet lifetime (seconds)", "Lifetime of new residual-leakage droplets while airborne or attached to a character. 0 = no timed expiry. Settled floor fluid uses its separate floor lifetime. Particle limits and scene cleanup still apply.");
            Plugin.DripOffsetX = Float(4, Residual, "PhysicalLocalOffsetX", 0, -.2f, .2f, "Launch offset X (meters)", "Local X offset from the native vaginal or anal anchor.");
            Plugin.DripOffsetY = Float(4, Residual, "PhysicalLocalOffsetY", 0, -.2f, .2f, "Launch offset Y (meters)", "Local Y offset from the native vaginal or anal anchor.");
            Plugin.DripOffsetZ = Float(4, Residual, "PhysicalLocalOffsetZ", 0, -.2f, .2f, "Launch offset Z (meters)", "Local Z offset from the native vaginal or anal anchor.");

            EmissionVariation.Angle = Float(11, Variation, "AngleDegrees", 30, 0, 180, "Maximum launch angle (degrees)", "Maximum deviation from each droplet's original launch direction. Applies to normal game fluid and residual leakage. Camera pour keeps its original trajectory. 0 disables angular variation.");
            EmissionVariation.Speed = Float(11, Variation, "SpeedPercent", 20, 0, 100, "Launch speed variation (%)", "Random speed variation after any launch multiplier. Applies to normal game fluid and residual leakage; camera pour is excluded. 20 means 80% to 120% of that speed. 0 disables speed variation.");

            Plugin.GroundLifetime = Float(10, Appearance, "GroundLifetimeSeconds", 57.64192f, 0, 600, "Settled floor lifetime (seconds)", "Lifetime counted from each droplet settling on the floor, independent of its emission lifetime. 0 = no timed expiry. Changes apply to existing floor fluid using its original settling time. Particle limits and scene cleanup still apply.");
            SlimeMaterial.Transparency = Float(10, Appearance, "TransparencyPercent", 30.567686f, 0, 100, "3D fluid transparency (%)", "0 = opaque; 100 = invisible. Applies immediately to moving, attached and settled fluid. Camera pour keeps its original appearance until surface contact. Cast shadows remain opaque regardless of this value.");
            SlimeMaterial.OriginalAppearance = Bind(10, Appearance, "UseOriginalGameAppearance", false, "Use original game appearance", "Normal particle fluid: enabled uses the original-game style from 0.1.35 mirror mode; disabled keeps the 0.1.39 style, including its highlights. Switches existing fluid immediately. Transparency still applies. Camera-pour appearance is unchanged.");
            // Retain prior values for appearance compatibility, including camera
            // contacts. These retired controls are not shown in the menu.
            SlimeMaterial.HighlightStrength = Hidden(10, Appearance, "SlimeHighlightStrength", 4.934498f, new AcceptableValueRange<float>(0, 10));
            SlimeMaterial.Mirror = Hidden(10, Appearance, "SlimeMirrorReflection", true);
            SlimeMaterial.MirrorStrength = Hidden(10, Appearance, "SlimeMirrorReflectionStrengthPercent", 100f, new AcceptableValueRange<float>(0, 100));
            TrailPhysics.ConfigureSettings(
                Float(10, Appearance, "SurfaceWidthPercent", 1, 1, 100, "Attached fluid thickness (%)", "Thickness of 3D fluid attached to or sliding over skin, clothes and hair. Lower values make it thinner. 100 = full reference thickness. Changes affect existing fluid immediately."),
                Bind(10, Appearance, "AnchorRangeRatio", 1.2f, "Attachment reach (radius multiplier)", "Larger values keep moving droplets connected to the same attachment over a longer distance. Smaller values let new attachment points form sooner. Measured in multiples of the native fluid interaction radius. Wet trails follow the actual contact path."),
                Bind(10, Appearance, "GroundPushThreshold", .02f, "Floor fluid settling threshold", "Higher values let floor fluid settle sooner; lower values keep it in simulation longer. Settling converts supported droplets to visible floor trails when neighboring particle forces fall below this value. 0 disables settling."));

            Plugin.BodyTrailWidth = Float(8, Flow, "BodyTrailWidthPercent", 18.34061f, 0, 200, "Skin and clothing trail width (%)", "Width of new wet marks from ordinary droplet contacts on the face, body and clothes. Camera pour uses the game's own marks on these surfaces. 100 = full reference brush width; 0 stops adding plugin marks. Existing marks keep their width.");
            Plugin.HairFlow = Bind(8, Flow, "Hair", true, "Enable hair trails", "Paint and simulate surface flow where ordinary droplets or camera pour touch hair strands.");
            Plugin.HairTrailWidth = Float(8, Flow, "HairTrailWidthPercent", 75.10918f, 0, 200, "Hair trail width (%)", "Width of new wet marks where ordinary droplets or camera pour touch hair. 100 = full reference brush width; 0 stops adding marks. Existing marks keep their width.");
            Plugin.HairOpacity = Float(8, Flow, "HairOpacity", .3930131f, 0, 1, "Hair trail opacity", "Maximum opacity of flowing hair trails. Lower values are more transparent; 0 hides the trails. Fluid amount and flow speed are unchanged. Applies immediately.");

            Plugin.Arousal = Bind(6, Arousal, "Enabled", true, "Enable clothing wetness from arousal", "Apply the configured wetness and transparency to lower-front clothing when the character's H arousal gauge reaches the threshold.");
            Plugin.Threshold = Float(6, Arousal, "GaugeThreshold", 70, 0, 100, "Arousal threshold (%)", "Apply the clothing settings when the character's native arousal gauge reaches this value.");
            Plugin.ArousalInterval = Float(6, Arousal, "IntervalSeconds", 6, .1f, 300, "Clothing update interval (seconds)", "Time between clothing updates while the gauge is at or above the threshold.");
            Plugin.ClothWet = Float(5, Clothing, "WetMinimum", .35f, 0, 1, "Clothing wetness after leakage or arousal", "On leakage or arousal wetness, raise the affected lower-front or lower-back clothing region to at least this wetness. Never lowers existing wetness.");
            Plugin.ClothTransparency = Float(5, Clothing, "TransparencyMinimum", .15f, 0, 1, "Clothing transparency after leakage or arousal", "Minimum transparency for the affected clothing region. 0 adds no transparency and preserves the current value.");
            Plugin.Debug = Bind(7, Diagnostics, "EventLogging", false, "Detailed event logging", "Log scene transitions, fluid creation, texture preservation and state cleanup. When disabled, retain only the load message and warnings or errors.");

            RemoveObsolete(9, Game, "MaxConcurrentPerOutlet");
            RemoveObsolete(4, Residual, "NativeFlowMaxConcurrentPerOutlet");
            RemoveObsolete(4, Residual, "Amount");
            RemoveObsolete(4, Residual, "RadiusMeters");
            RemoveObsolete(6, Arousal, "Amount");
            RemoveObsolete(6, Arousal, "RadiusMeters");
            // These entries belong to removed settings from earlier releases.
            RemoveLegacy(4, "IncludeGamePhysicalFlows", Plugin.IncludeGameFlows);
            RemoveLegacy(8, "Clothes");
            RemoveLegacy(4, "PhysicalParticleCount");
            RemoveLegacy(4, "PhysicalParticleInterval");
            RemoveLegacy(4, "PhysicalDownwardSpeed");
            config.Save();
        }
        finally { config.SaveOnConfigSet = autoSave; }
    }

    private static void RemoveObsolete(int oldGroup, string group, string key)
    {
        var definition = new ConfigDefinition(group, key);
        if (existing.Contains(definition)) { config.Bind(definition, ""); config.Remove(definition); }
        RemoveLegacy(oldGroup, key);
    }

    private static void ReadSections()
    {
        if (!File.Exists(config.ConfigFilePath)) return;
        string section = "";
        foreach (string raw in File.ReadLines(config.ConfigFilePath))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (line[0] == '[' && line[^1] == ']')
            {
                section = line[1..^1];
                if (!Groups.Contains(section) && section.Length > 2 && section[2] == ' ' && int.TryParse(section[..2], out int id))
                    legacySections[id] = section;
            }
            else if (section.Length > 0 && line.IndexOf('=') is int equals && equals >= 0)
                existing.Add(new ConfigDefinition(section, line[..equals].Trim()));
        }
    }

    private static ConfigEntry<float> Float(int oldGroup, string group, string key, float value, float min, float max, string label, string description) =>
        Bind(oldGroup, group, key, value, label, description, new AcceptableValueRange<float>(min, max));

    private static ConfigEntry<T> Hidden<T>(int oldGroup, string group, string key, T value, AcceptableValueBase range = null)
    {
        var entry = Bind(oldGroup, group, key, value, key,
            "Compatibility value retained from earlier versions. This retired control is hidden from the settings menu.", range);
        foreach (var tag in entry.Description.Tags)
            if (tag is ConfigurationManagerAttributes attributes) attributes.Browsable = false;
        return entry;
    }

    private static ConfigEntry<T> Bind<T>(int oldGroup, string group, string key, T value, string label, string description, AcceptableValueBase range = null)
    {
        var entry = config.Bind(group, key, value, new ConfigDescription(description, range,
            new ConfigurationManagerAttributes { DispName = label, Order = order-- }));
        if (legacySections.TryGetValue(oldGroup, out string oldSection))
        {
            var old = new ConfigDefinition(oldSection, key);
            if (existing.Contains(old))
            {
                string serialized = config.Bind(old, "").Value;
                if (!existing.Contains(entry.Definition)) entry.SetSerializedValue(serialized);
                config.Remove(old);
            }
        }
        return entry;
    }

    private static void RemoveLegacy(int group, string key, ConfigEntry<bool> replacement = null)
    {
        if (!legacySections.TryGetValue(group, out string section)) return;
        var old = new ConfigDefinition(section, key);
        if (!existing.Contains(old)) return;
        string value = config.Bind(old, "").Value;
        if (replacement != null && !existing.Contains(replacement.Definition) &&
            !(legacySections.TryGetValue(9, out string game) && existing.Contains(new ConfigDefinition(game, "Enabled"))))
            replacement.SetSerializedValue(value);
        config.Remove(old);
    }
}
