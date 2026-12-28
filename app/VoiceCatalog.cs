namespace PhoneDots;

/// <summary>A voice you can pick. Real voices name a person of the voice model, and how much smaller to make them.</summary>
public sealed record VoiceChoice(VoiceEffect Effect, string Name, string Description, string Group, int Person = -1, float Size = 1)
{
    public bool IsReal => Person >= 0;
}

public static class VoiceCatalog
{
    public static readonly VoiceChoice[] All =
    {
        new(VoiceEffect.None, "My voice", "No change", ""),
        new(VoiceEffect.Woman, "Woman", "A woman's voice", "Real voices", 0),
        new(VoiceEffect.Man, "Man", "A man's voice", "Real voices", 1),
        new(VoiceEffect.Child, "Child", "A child's voice", "Real voices", 2, 1.06f),
        new(VoiceEffect.Robot, "Robot", "One flat note", "Effects"),
        new(VoiceEffect.Radio, "Radio", "Walkie-talkie", "Effects"),
        new(VoiceEffect.Deep, "Giant", "Big and slow-sounding", "Effects"),
        new(VoiceEffect.High, "Helium", "Small and squeaky", "Effects"),
    };

    public static VoiceChoice Get(VoiceEffect effect) => All.FirstOrDefault(v => v.Effect == Current(effect)) ?? All[0];

    /// <summary>Version 1.0 had three women and three men; settings saved then may still name them.</summary>
    public static VoiceEffect Current(VoiceEffect effect) => effect switch
    {
        VoiceEffect.WarmWoman or VoiceEffect.BrightWoman => VoiceEffect.Woman,
        VoiceEffect.DeepMan or VoiceEffect.CalmMan => VoiceEffect.Man,
        _ => effect
    };
}
