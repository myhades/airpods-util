using AirPodsUtility.Host.Audio.Enhance;
using AirPodsUtility.Host.Audio.Onnx;
using AirPodsUtility.Host.Core;

namespace AirPodsUtility.Host.Audio;

/// <summary>Load and swap the complete mode together. The gain belongs between the model and enhancement.</summary>
internal sealed record MicPreset(string Id, Func<IMicStage>? Create)
{
    private static readonly MicPreset Standard = new("gtcrn-vd",
        () => new MicChain(new Spectrum16kStage(), new MakeUpGain()));
    private static readonly MicPreset Isolation = new("dpdfnet2+appleInspired", CreateIsolation);
    private static readonly MicPreset Wide = new("raw", null);

    public static MicPreset For(MicMode mode) => mode switch
    {
        MicMode.Standard => Standard,
        MicMode.VoiceIsolation => Isolation,
        MicMode.WideSpectrum => Wide,
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    private static IMicStage CreateIsolation()
    {
        IMicStage model = new DpdfNetStage();
        try
        {
            return new MicChain(model, new MakeUpGain(), VoiceEnhancements.AppleInspired());
        }
        catch
        {
            model.Dispose();
            throw;
        }
    }

    // Preserve the same +12 dB input compensation for all modes, including Raw.
    internal static void ApplyGain(Span<float> samples)
    {
        foreach (ref float sample in samples)
        {
            sample *= 4f;
        }
    }

    private sealed class MakeUpGain : IMicStage
    {
        public void Process(Span<float> frame) => ApplyGain(frame);
    }
}
