namespace PhoneDots;

/// <summary>A voice you can pick. Woman, Man and Child have a usual pitch in Hz that yours is brought to.</summary>
public sealed record VoiceChoice(VoiceEffect Effect, string Name, string Description, string Group, int Pitch = 0)
{
    public bool IsPerson => Pitch > 0;
}

public static class VoiceCatalog
{
    public static readonly VoiceChoice[] All =
    {
        new(VoiceEffect.None, "My voice", "No change", ""),
        new(VoiceEffect.Woman, "Woman", "Higher and lighter", "Voices", 185),
        new(VoiceEffect.Man, "Man", "Lower and fuller", "Voices", 108),
        new(VoiceEffect.Child, "Child", "High and small", "Voices", 265),
        new(VoiceEffect.Robot, "Robot", "One flat note", "Effects"),
        new(VoiceEffect.Radio, "Radio", "Walkie-talkie", "Effects"),
        new(VoiceEffect.Deep, "Giant", "Big and slow-sounding", "Effects"),
        new(VoiceEffect.High, "Helium", "Small and squeaky", "Effects"),
    };

    public static VoiceChoice Get(VoiceEffect effect) => All.FirstOrDefault(v => v.Effect == Current(effect)) ?? All[0];

    /// <summary>Older versions had more women and men; settings saved then may still name them.</summary>
    public static VoiceEffect Current(VoiceEffect effect) => effect switch
    {
        VoiceEffect.WarmWoman or VoiceEffect.BrightWoman or VoiceEffect.YoungWoman => VoiceEffect.Woman,
        VoiceEffect.DeepMan or VoiceEffect.CalmMan or VoiceEffect.YoungMan => VoiceEffect.Man,
        _ => effect
    };
}
