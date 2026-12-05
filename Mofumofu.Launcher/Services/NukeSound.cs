using System;
using System.Threading.Tasks;
using NAudio.Wave;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 核弹按钮的现场合成音效：按住期间越升越尖的警报、最后三秒的滴答、发射时的爆炸。
/// 全部实时合成不落盘；声卡不可用时静默降级，不影响发射流程。
/// </summary>
internal sealed class NukeSound : IDisposable
{
    private const int SampleRate = 44100;

    private WaveOutEvent? _sirenOutput;
    private Synth? _siren;
    private bool _broken;

    public void StartSiren()
    {
        if (_broken || _sirenOutput is not null) return;

        try
        {
            _siren = new Synth { Frequency = 240, Gain = 0, Modulation = 0.3, ModulationRate = 3.4 };
            _sirenOutput = new WaveOutEvent { DesiredLatency = 120 };
            _sirenOutput.Init(_siren);
            _sirenOutput.Play();
        }
        catch
        {
            _broken = true;
            StopSiren();
        }
    }

    public void SetSiren(double progress)
    {
        if (_siren is null) return;

        double p = Math.Clamp(progress, 0, 1);
        _siren.Frequency = 240 + 640 * p;
        _siren.Gain = 0.025 + 0.1 * p;
    }

    public void StopSiren()
    {
        try
        {
            _sirenOutput?.Stop();
            _sirenOutput?.Dispose();
        }
        catch
        {
            // 设备已经被系统回收：没有需要清理的东西。
        }

        _sirenOutput = null;
        _siren = null;
    }

    public void Beep() =>
        PlayOnce(new Synth { Frequency = 1180, Gain = 0.16, Decay = 0.99935 }, 170);

    public void Boom() =>
        PlayOnce(new Synth { Frequency = 46, Gain = 0.62, Noise = 0.82, Decay = 0.999955 }, 1750);

    private static void PlayOnce(Synth synth, int milliseconds)
    {
        try
        {
            var output = new WaveOutEvent { DesiredLatency = 60 };
            output.Init(synth);
            output.Play();
            _ = Task.Delay(milliseconds).ContinueWith(_ =>
            {
                try
                {
                    output.Stop();
                    output.Dispose();
                }
                catch
                {
                    // 播放结束时设备可能已经不在了。
                }
            });
        }
        catch
        {
            // 没声卡就当哑弹。
        }
    }

    public void Dispose() => StopSiren();

    private sealed class Synth : IWaveProvider
    {
        private readonly Random _random = new();
        private double _phase;
        private double _lfo;
        private double _envelope = 1;

        public WaveFormat WaveFormat { get; } = new(SampleRate, 16, 1);

        public double Frequency { get; set; } = 440;

        public double Gain { get; set; }

        /// <summary>白噪声占比：爆炸靠它出「轰」的质感。</summary>
        public double Noise { get; set; }

        /// <summary>每采样的包络衰减系数，1 表示不衰减。</summary>
        public double Decay { get; set; } = 1;

        /// <summary>频率被低频正弦调制的深度与速率：警报的「呜——呜——」。</summary>
        public double Modulation { get; set; }

        public double ModulationRate { get; set; }

        public int Read(byte[] buffer, int offset, int count)
        {
            double step = 2 * Math.PI / SampleRate;
            int frames = count / 2;

            for (int i = 0; i < frames; i++)
            {
                _lfo += step * ModulationRate;
                if (_lfo > 2 * Math.PI) _lfo -= 2 * Math.PI;

                double frequency = Frequency * (1 + Modulation * Math.Sin(_lfo));
                _phase += step * frequency;
                if (_phase > 2 * Math.PI) _phase -= 2 * Math.PI;

                double tone = Math.Sin(_phase);
                double sample = Noise > 0
                    ? tone * (1 - Noise) + (_random.NextDouble() * 2 - 1) * Noise
                    : tone;
                double value = sample * Gain * _envelope;
                _envelope *= Decay;

                short pcm = (short)Math.Clamp(value * 32767, short.MinValue, short.MaxValue);
                buffer[offset++] = (byte)(pcm & 0xFF);
                buffer[offset++] = (byte)((pcm >> 8) & 0xFF);
            }

            return frames * 2;
        }
    }
}
