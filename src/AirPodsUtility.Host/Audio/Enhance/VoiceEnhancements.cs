using AirPodsUtility.Host.Audio.Dsp;

namespace AirPodsUtility.Host.Audio.Enhance;

/// <summary>Fixed Voice Isolation post-processing, after the model and 4x gain.</summary>
internal static class VoiceEnhancements
{
    // With leveller: the target puts speech at the loudness of Off; a trailing make-up gain restores what the
    // compressor after it takes off (raising the target instead would only push the compressor harder).
    public static IMicStage AppleInspired() => new MicChain(
        new Equalizer(Hp(90f), Peak(300f, 1f, -2f), Peak(3000f, 0.7f, 2f), HighShelf(10000f, 1.5f)),
        new Leveller(targetDb: -23.6f),
        new DeEsser(thresholdDb: -42f),
        new Compressor(thresholdDb: -28f, 2.5f, 8f, 5f, 150f),
        new Expander(thresholdDb: -48f, 2f, -10f),
        new Gain(3.9f));

    private static Biquad Hp(float hz) => Biquad.HighPass(Level.SampleRate, hz, 0.7071f);

    private static Biquad Peak(float hz, float q, float gainDb) => Biquad.Peaking(Level.SampleRate, hz, q, gainDb);

    private static Biquad HighShelf(float hz, float gainDb) => Biquad.HighShelf(Level.SampleRate, hz, 0.7071f, gainDb);
}
