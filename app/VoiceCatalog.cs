namespace PhoneDots;

/// <summary>A voice you can pick. Real voices name a speaker of the voice model and that speaker's usual pitch in Hz.</summary>
public sealed record VoiceChoice(VoiceEffect Effect, string Name, string Description, string Group, int Speaker = -1, float Pitch = 0)
{
    public bool IsReal => Speaker >= 0;
}

public static class VoiceCatalog
{
    public static readonly VoiceChoice[] All =
    {
        new(VoiceEffect.None, "My voice", "No change", ""),
        new(VoiceEffect.Woman, "Woman", "Clear, everyday", "Real voices", 51, 205),
        new(VoiceEffect.Man, "Man", "Clear, everyday", "Real voices", 3, 118),
        new(VoiceEffect.WarmWoman, "Warm woman", "Lower and softer", "Real voices", 98, 188),
        new(VoiceEffect.DeepMan, "Deep man", "Low and full", "Real voices", 17, 98),
        new(VoiceEffect.BrightWoman, "Bright woman", "Light and lively", "Real voices", 10, 224),
        new(VoiceEffect.CalmMan, "Calm man", "Even and relaxed", "Real voices", 101, 110),
        new(VoiceEffect.Robot, "Robot", "One flat note", "Effects"),
        new(VoiceEffect.Radio, "Radio", "Walkie-talkie", "Effects"),
        new(VoiceEffect.Deep, "Giant", "Big and slow-sounding", "Effects"),
        new(VoiceEffect.High, "Helium", "Small and squeaky", "Effects"),
    };

    public static VoiceChoice Get(VoiceEffect effect) => All.FirstOrDefault(v => v.Effect == effect) ?? All[0];
}
