using AirPodsUtility.Host.Audio.Dsp;

namespace AirPodsUtility.Host.Audio.Onnx;

/// <summary>
/// GTCRN-vd from the FastEnhancer onnx-vd release (SNU, MIT), with a sqrt-Hann window. Each hop takes the 257-bin
/// spectrum of a 512-sample frame plus its caches and returns the enhanced spectrum. Runs on the low band through
/// <see cref="BandSplit16k"/>; the hop of 256 goes through a <see cref="FrameFifo"/>. Delay at 16 kHz:
/// (512 - 256) + FIFO (256 - gcd(160, 256)) = 256 + 224 = 480 samples (30 ms), plus the band split.
/// No allocation per frame; one caller at a time.
/// </summary>
internal sealed class Spectrum16kStage : IMicStage
{
    private const string FileName = "fevd_gtcrn_spec.onnx";
    private const int FftSize = 512;
    private const int Hop = 256;

    private readonly OnnxModel _model;
    private readonly Stft _stft;
    private readonly FrameFifo _fifo;
    private readonly BandSplit16k _split;
    private readonly float[] _low = new float[BandSplit16k.Block];
    private readonly float[] _block;

    public Spectrum16kStage()
    {
        _stft = new Stft(FftSize, Hop);
        _fifo = new FrameFifo(BandSplit16k.Block, Hop);
        _block = new float[Hop];
        _model = new OnnxModel(FileName);
        if (_model.Input.Length != 2 * _stft.Bins || _model.Output.Length != 2 * _stft.Bins)
        {
            _model.Dispose();
            throw new InvalidOperationException($"{FileName}: spectrum tensors are not {_stft.Bins} bins.");
        }
        _split = new BandSplit16k(_stft.LatencySamples + _fifo.LatencySamples);
    }

    public void Process(Span<float> frame)
    {
        _split.Split(frame, _low);
        _fifo.PushInput(_low);
        while (_fifo.PopBlock(_block))
        {
            _stft.Analyze(_block, _model.Input);
            _model.Run();
            _stft.Synthesize(_model.Output, _block);
            _fifo.PushBlock(_block);
        }
        _fifo.PopOutput(_low);
        _split.Merge(_low, frame);
    }

    public void Dispose() => _model.Dispose();
}
