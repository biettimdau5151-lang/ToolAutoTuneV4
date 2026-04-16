#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <sstream>
#include <string>
#include <vector>

namespace
{
    constexpr double kPi = 3.14159265358979323846;

    struct DetectionResult
    {
        bool success = false;
        int bpm = 0;
        int keyIndex = 0;
        int scaleIndex = 2; // 0=Major,1=Minor,2=Chromatic
        double confidence = 0.0;
        std::string message;
    };

    uint16_t ReadLE16(const uint8_t* p)
    {
        return static_cast<uint16_t>(p[0] | (p[1] << 8));
    }

    uint32_t ReadLE32(const uint8_t* p)
    {
        return static_cast<uint32_t>(p[0] | (p[1] << 8) | (p[2] << 16) | (p[3] << 24));
    }

    bool LoadWavMono(const std::string& rawPath, std::vector<float>& mono, int& sampleRate, std::string& error)
    {
        std::filesystem::path path(rawPath);
        std::ifstream file(path, std::ios::binary);
        if (!file)
        {
            error = "cannot open wav";
            return false;
        }

        file.seekg(0, std::ios::end);
        std::streamoff fsize = file.tellg();
        if (fsize < 44)
        {
            error = "wav too small";
            return false;
        }
        file.seekg(0, std::ios::beg);

        std::vector<uint8_t> bytes(static_cast<size_t>(fsize));
        file.read(reinterpret_cast<char*>(bytes.data()), static_cast<std::streamsize>(bytes.size()));
        if (!file)
        {
            error = "read failed";
            return false;
        }

        if (std::string_view(reinterpret_cast<const char*>(bytes.data()), 4) != "RIFF" ||
            std::string_view(reinterpret_cast<const char*>(bytes.data() + 8), 4) != "WAVE")
        {
            error = "not wave";
            return false;
        }

        uint16_t format = 0;
        uint16_t channels = 0;
        uint16_t bits = 0;
        sampleRate = 0;
        uint32_t dataOffset = 0;
        uint32_t dataSize = 0;

        size_t pos = 12;
        while ((pos + 8) <= bytes.size())
        {
            const char* id = reinterpret_cast<const char*>(bytes.data() + pos);
            uint32_t chunkSize = ReadLE32(bytes.data() + pos + 4);
            size_t chunkData = pos + 8;
            if ((chunkData + chunkSize) > bytes.size()) break;

            if (std::string_view(id, 4) == "fmt ")
            {
                if (chunkSize < 16)
                {
                    error = "bad fmt";
                    return false;
                }
                format = ReadLE16(bytes.data() + chunkData + 0);
                channels = ReadLE16(bytes.data() + chunkData + 2);
                sampleRate = static_cast<int>(ReadLE32(bytes.data() + chunkData + 4));
                bits = ReadLE16(bytes.data() + chunkData + 14);
            }
            else if (std::string_view(id, 4) == "data")
            {
                dataOffset = static_cast<uint32_t>(chunkData);
                dataSize = chunkSize;
            }

            pos = chunkData + chunkSize + (chunkSize % 2);
        }

        if (channels == 0 || sampleRate <= 0 || dataOffset == 0 || dataSize == 0)
        {
            error = "missing chunks";
            return false;
        }

        if (format != 1 && format != 3)
        {
            error = "unsupported wav format";
            return false;
        }

        int bps = bits / 8;
        if (bps <= 0)
        {
            error = "invalid bits";
            return false;
        }

        size_t frameSize = static_cast<size_t>(channels) * static_cast<size_t>(bps);
        if (frameSize == 0)
        {
            error = "invalid frame";
            return false;
        }

        size_t frameCount = dataSize / frameSize;
        mono.clear();
        mono.reserve(frameCount);

        const uint8_t* data = bytes.data() + dataOffset;
        for (size_t frame = 0; frame < frameCount; frame++)
        {
            const uint8_t* framePtr = data + frame * frameSize;
            double sum = 0.0;

            for (uint16_t ch = 0; ch < channels; ch++)
            {
                const uint8_t* sp = framePtr + static_cast<size_t>(ch) * static_cast<size_t>(bps);
                double v = 0.0;
                if (format == 3 && bits == 32)
                {
                    float f;
                    std::memcpy(&f, sp, sizeof(float));
                    v = f;
                }
                else if (bits == 16)
                {
                    int16_t s = static_cast<int16_t>(ReadLE16(sp));
                    v = static_cast<double>(s) / 32768.0;
                }
                else if (bits == 32)
                {
                    int32_t s = static_cast<int32_t>(ReadLE32(sp));
                    v = static_cast<double>(s) / 2147483648.0;
                }
                else
                {
                    error = "unsupported bit depth";
                    return false;
                }
                sum += v;
            }
            mono.push_back(static_cast<float>(sum / channels));
        }

        if (mono.size() < static_cast<size_t>(sampleRate) * 2)
        {
            error = "audio too short";
            return false;
        }
        return true;
    }

    int EstimateTempo(const std::vector<float>& samples, int sampleRate, double& confidence)
    {
        confidence = 0.0;
        constexpr int frame = 1024;
        constexpr int hop = 512;
        int frameCount = static_cast<int>((samples.size() - frame) / hop);
        if (frameCount < 32) return 0;

        std::vector<double> energy(static_cast<size_t>(frameCount), 0.0);
        for (int i = 0; i < frameCount; i++)
        {
            int start = i * hop;
            double sum = 0.0;
            for (int j = 0; j < frame; j++)
            {
                double x = samples[static_cast<size_t>(start + j)];
                sum += x * x;
            }
            energy[static_cast<size_t>(i)] = std::sqrt(sum / frame);
        }

        std::vector<double> onset(static_cast<size_t>(frameCount), 0.0);
        double onsetSum = 0.0;
        for (int i = 1; i < frameCount; i++)
        {
            double d = energy[static_cast<size_t>(i)] - energy[static_cast<size_t>(i - 1)];
            if (d < 0) d = 0;
            onset[static_cast<size_t>(i)] = d;
            onsetSum += d;
        }
        if (onsetSum <= 1e-9) return 0;

        double onsetMean = onsetSum / frameCount;
        for (double& v : onset) v = std::max(0.0, v - onsetMean * 0.25);

        double frameRate = static_cast<double>(sampleRate) / hop;
        int minLag = static_cast<int>(std::round(frameRate * 60.0 / 180.0));
        int maxLag = static_cast<int>(std::round(frameRate * 60.0 / 70.0));
        maxLag = std::min(maxLag, frameCount - 1);
        if (minLag >= maxLag) return 0;

        double bestScore = -1.0;
        double secondScore = -1.0;
        int bestLag = 0;
        for (int lag = minLag; lag <= maxLag; lag++)
        {
            double score = 0.0;
            for (int i = lag; i < frameCount; i++) score += onset[static_cast<size_t>(i)] * onset[static_cast<size_t>(i - lag)];
            if (score > bestScore)
            {
                secondScore = bestScore;
                bestScore = score;
                bestLag = lag;
            }
            else if (score > secondScore)
            {
                secondScore = score;
            }
        }
        if (bestLag <= 0 || bestScore <= 0) return 0;

        double bpm = 60.0 * frameRate / bestLag;
        if (bpm < 70) bpm *= 2.0;
        if (bpm > 180) bpm /= 2.0;
        bpm = std::clamp(bpm, 60.0, 200.0);
        confidence = std::clamp((bestScore <= 1e-12 ? 0.0 : (bestScore - std::max(0.0, secondScore)) / bestScore), 0.0, 1.0);
        return static_cast<int>(std::round(bpm));
    }

    std::array<double, 12> NormalizeProfile(const std::array<double, 12>& p)
    {
        double n = 0.0;
        for (double v : p) n += v * v;
        std::array<double, 12> out = p;
        if (n <= 1e-12) return out;
        n = std::sqrt(n);
        for (double& v : out) v /= n;
        return out;
    }

    const std::array<double, 12> kMajorProfile = NormalizeProfile({6.35, 2.23, 3.48, 2.33, 4.38, 4.09, 2.52, 5.19, 2.39, 3.66, 2.29, 2.88});
    const std::array<double, 12> kMinorProfile = NormalizeProfile({6.33, 2.68, 3.52, 5.38, 2.60, 3.53, 2.54, 4.75, 3.98, 2.69, 3.34, 3.17});
    const std::array<double, 12> kMajorTemperleyProfile = NormalizeProfile({0.748, 0.060, 0.488, 0.082, 0.670, 0.460, 0.096, 0.715, 0.104, 0.366, 0.057, 0.400});
    const std::array<double, 12> kMinorTemperleyProfile = NormalizeProfile({0.712, 0.084, 0.474, 0.618, 0.049, 0.460, 0.105, 0.747, 0.404, 0.067, 0.133, 0.330});
    const std::array<bool, 12> kMajorScaleMask = {true, false, true, false, true, true, false, true, false, true, false, true};
    const std::array<bool, 12> kMinorScaleMask = {true, false, true, true, false, true, false, true, true, false, true, false};

    double Goertzel(const std::vector<float>& samples, int start, int length, int sampleRate, double freq)
    {
        if (freq <= 0.0 || length <= 1 || sampleRate <= 0) return 0.0;
        const double nyquist = (sampleRate * 0.5) - 5.0;
        if (freq >= nyquist) return 0.0;

        // Use exact target frequency instead of FFT-bin rounding to improve key precision.
        const double omega = (2.0 * kPi * freq) / sampleRate;
        const double coeff = 2.0 * std::cos(omega);
        double s1 = 0.0;
        double s2 = 0.0;

        const int denom = std::max(1, length - 1);
        for (int i = 0; i < length; i++)
        {
            const double w = 0.5 - (0.5 * std::cos((2.0 * kPi * i) / denom));
            const double x = samples[static_cast<size_t>(start + i)] * w;
            const double s0 = x + (coeff * s1) - s2;
            s2 = s1;
            s1 = s0;
        }

        const double power = (s1 * s1) + (s2 * s2) - (coeff * s1 * s2);
        return std::max(0.0, power / length);
    }

    double CentsToRatio(double cents)
    {
        return std::pow(2.0, cents / 1200.0);
    }

    double ComputeRms(const std::vector<float>& samples, int start, int length)
    {
        if (length <= 0 || start < 0 || (start + length) > static_cast<int>(samples.size()))
        {
            return 0.0;
        }

        double sum = 0.0;
        for (int i = 0; i < length; i++)
        {
            const double x = samples[static_cast<size_t>(start + i)];
            sum += x * x;
        }
        return std::sqrt(sum / length);
    }

    std::vector<float> BuildHarmonicSignal(const std::vector<float>& input, int sampleRate)
    {
        if (input.empty() || sampleRate <= 0)
        {
            return input;
        }

        // Light band-limited view for tonal analysis:
        // - remove sub rumble (HP around 42 Hz)
        // - tame very high percussive content (LP around 4.2 kHz)
        std::vector<float> output(input.size(), 0.0f);

        const double hpCut = 42.0;
        const double lpCut = 4200.0;
        const double hpAlpha = std::exp((-2.0 * kPi * hpCut) / sampleRate);
        const double lpAlpha = std::exp((-2.0 * kPi * lpCut) / sampleRate);

        double hpState = 0.0;
        double lpState = 0.0;
        double prevIn = 0.0;

        for (size_t i = 0; i < input.size(); i++)
        {
            const double x = input[i];

            // One-pole high-pass.
            hpState = (hpAlpha * (hpState + x - prevIn));
            prevIn = x;

            // One-pole low-pass.
            lpState = ((1.0 - lpAlpha) * hpState) + (lpAlpha * lpState);

            const double y = std::clamp(lpState * 1.35, -1.0, 1.0);
            output[i] = static_cast<float>(y);
        }

        return output;
    }

    double EvaluateTuningCandidate(const std::vector<float>& samples, int sampleRate, double cents)
    {
        constexpr int frameSize = 4096;
        if (samples.size() < static_cast<size_t>(frameSize) || sampleRate <= 0)
        {
            return -1e9;
        }

        const double ratio = CentsToRatio(cents);
        const int total = static_cast<int>(samples.size());

        std::array<int, 4> starts = {
            0,
            std::max(0, (total / 3) - (frameSize / 2)),
            std::max(0, ((total * 2) / 3) - (frameSize / 2)),
            std::max(0, total - frameSize)
        };

        std::array<double, 12> framePc{};
        double score = 0.0;
        int used = 0;

        for (int pos : starts)
        {
            if ((pos + frameSize) > total) continue;
            const double rms = ComputeRms(samples, pos, frameSize);
            if (rms < 0.0035) continue;

            framePc.fill(0.0);
            for (int pc = 0; pc < 12; pc++)
            {
                double e = 0.0;
                for (int octave = 3; octave <= 5; octave++)
                {
                    const int midi = (octave + 1) * 12 + pc;
                    const double f = 440.0 * std::pow(2.0, (midi - 69) / 12.0) * ratio;
                    if (f < 85.0 || f > 1500.0) continue;

                    const double fundamental = Goertzel(samples, pos, frameSize, sampleRate, f);
                    const double harmonic2 = Goertzel(samples, pos, frameSize, sampleRate, f * 2.0);
                    e += fundamental + (harmonic2 * 0.28);
                }
                framePc[static_cast<size_t>(pc)] = std::log1p(e);
            }

            double totalPc = 0.0;
            for (double v : framePc) totalPc += v;
            if (totalPc <= 1e-9) continue;

            for (double& v : framePc) v /= totalPc;

            double peak = framePc[0];
            double entropy = 0.0;
            for (double p : framePc)
            {
                peak = std::max(peak, p);
                if (p > 1e-12) entropy -= p * std::log(p);
            }
            const double clarity = std::clamp(1.0 - (entropy / std::log(12.0)), 0.0, 1.0);
            score += (clarity * 0.75) + (peak * 0.70) + (rms * 0.25);
            used++;
        }

        if (used == 0)
        {
            return -1e9;
        }

        return score / used;
    }

    double EstimateGlobalTuningCents(const std::vector<float>& samples, int sampleRate)
    {
        if (samples.size() < static_cast<size_t>(sampleRate) * 2)
        {
            return 0.0;
        }

        double bestCents = 0.0;
        double bestScore = -1e9;

        for (double cents = -42.0; cents <= 42.0; cents += 6.0)
        {
            const double score = EvaluateTuningCandidate(samples, sampleRate, cents);
            if (score > bestScore)
            {
                bestScore = score;
                bestCents = cents;
            }
        }

        double refineBest = bestCents;
        double refineScore = bestScore;
        for (double cents = bestCents - 6.0; cents <= bestCents + 6.0; cents += 1.0)
        {
            const double score = EvaluateTuningCandidate(samples, sampleRate, cents);
            if (score > refineScore)
            {
                refineScore = score;
                refineBest = cents;
            }
        }

        return std::clamp(refineBest, -48.0, 48.0);
    }

    void CircularSmooth(std::array<double, 12>& values, double neighborWeight)
    {
        if (neighborWeight <= 0.0) return;
        neighborWeight = std::clamp(neighborWeight, 0.0, 0.49);
        const double centerWeight = 1.0 - (neighborWeight * 2.0);
        const std::array<double, 12> src = values;
        for (int i = 0; i < 12; i++)
        {
            const int prev = (i + 11) % 12;
            const int next = (i + 1) % 12;
            values[static_cast<size_t>(i)] =
                (src[static_cast<size_t>(i)] * centerWeight) +
                (src[static_cast<size_t>(prev)] * neighborWeight) +
                (src[static_cast<size_t>(next)] * neighborWeight);
        }
    }

    bool ExtractChroma(const std::vector<float>& samples, int sampleRate, double tuningCents, std::array<double, 12>& chroma, double& tonalClarity)
    {
        chroma.fill(0.0);
        tonalClarity = 0.0;

        constexpr int frameSize = 4096;
        constexpr int hop = 2048;
        int frameCount = static_cast<int>((samples.size() - frameSize) / hop);
        if (frameCount < 4) return false;
        const double tuningRatio = CentsToRatio(tuningCents);

        std::array<double, 12> frameChroma{};
        int used = 0;

        for (int frame = 0; frame < frameCount; frame++)
        {
            int start = frame * hop;
            double rms = ComputeRms(samples, start, frameSize);
            if (rms < 0.004) continue;

            frameChroma.fill(0.0);
            for (int pc = 0; pc < 12; pc++)
            {
                double e = 0.0;
                for (int octave = 2; octave <= 6; octave++)
                {
                    const int midi = (octave + 1) * 12 + pc;
                    const double freq = 440.0 * std::pow(2.0, (midi - 69) / 12.0) * tuningRatio;
                    if (freq < 65.0 || freq > 1700.0) continue;

                    const double octaveWeight = octave <= 3 ? 1.00 : (octave == 4 ? 1.10 : 0.92);
                    const double fundamental = Goertzel(samples, start, frameSize, sampleRate, freq);
                    const double harmonic2 = Goertzel(samples, start, frameSize, sampleRate, freq * 2.0);
                    const double harmonic3 = octave >= 5
                        ? 0.0
                        : Goertzel(samples, start, frameSize, sampleRate, freq * 3.0);
                    const double combined = fundamental + (harmonic2 * 0.34) + (harmonic3 * 0.16);
                    e += combined * octaveWeight;
                }
                frameChroma[static_cast<size_t>(pc)] = std::log1p(e);
            }

            double total = 0.0;
            for (double v : frameChroma) total += v;
            if (total <= 1e-9) continue;

            for (double& v : frameChroma) v /= total;
            double peak = frameChroma[0];
            double entropy = 0.0;
            for (double p : frameChroma)
            {
                peak = std::max(peak, p);
                if (p > 1e-12) entropy -= p * std::log(p);
            }
            const double frameClarity = std::clamp(1.0 - (entropy / std::log(12.0)), 0.0, 1.0);
            if (frameClarity < 0.018 && peak < 0.14)
            {
                continue;
            }

            const double frameWeight = std::clamp((frameClarity * 0.82) + (peak * 0.54) + (rms * 0.32), 0.22, 1.35);
            for (size_t i = 0; i < chroma.size(); i++)
            {
                chroma[i] += std::sqrt(frameChroma[i]) * frameWeight;
            }
            used++;
        }

        if (used < 3) return false;

        double total = 0.0;
        for (double v : chroma) total += v;
        if (total <= 1e-9) return false;
        for (double& v : chroma) v /= total;

        double minValue = chroma[0];
        for (int i = 1; i < 12; i++)
        {
            minValue = std::min(minValue, chroma[static_cast<size_t>(i)]);
        }

        for (double& v : chroma)
        {
            v = std::max(0.0, v - (minValue * 0.70));
        }

        total = 0.0;
        for (double v : chroma) total += v;
        if (total <= 1e-9) return false;
        for (double& v : chroma) v /= total;

        // Mild circular smoothing improves robustness against vibrato and micro detune.
        CircularSmooth(chroma, 0.11);
        total = 0.0;
        for (double v : chroma) total += v;
        if (total <= 1e-9) return false;
        for (double& v : chroma) v /= total;

        double entropy = 0.0;
        for (double p : chroma)
        {
            if (p > 1e-12) entropy -= p * std::log(p);
        }
        tonalClarity = std::clamp(1.0 - (entropy / std::log(12.0)), 0.0, 1.0);
        return true;
    }

    bool ExtractBassChroma(const std::vector<float>& samples, int sampleRate, double tuningCents, std::array<double, 12>& bassChroma, double& bassClarity)
    {
        bassChroma.fill(0.0);
        bassClarity = 0.0;

        constexpr int frameSize = 8192;
        constexpr int hop = 4096;
        int frameCount = static_cast<int>((samples.size() - frameSize) / hop);
        if (frameCount < 2) return false;
        const double tuningRatio = CentsToRatio(tuningCents);

        std::array<double, 12> framePc{};
        int used = 0;
        for (int frame = 0; frame < frameCount; frame++)
        {
            int start = frame * hop;
            double rms = ComputeRms(samples, start, frameSize);
            if (rms < 0.0035) continue;

            framePc.fill(0.0);
            for (int pc = 0; pc < 12; pc++)
            {
                double e = 0.0;
                for (int octave = 1; octave <= 3; octave++)
                {
                    int midi = (octave + 1) * 12 + pc;
                    double freq = 440.0 * std::pow(2.0, (midi - 69) / 12.0) * tuningRatio;
                    if (freq < 30.0 || freq > 260.0) continue;

                    double octaveWeight = octave == 1 ? 1.38 : (octave == 2 ? 1.12 : 0.76);
                    double base = Goertzel(samples, start, frameSize, sampleRate, freq);
                    double harmonic2 = Goertzel(samples, start, frameSize, sampleRate, freq * 2.0);
                    double harmonic3 = Goertzel(samples, start, frameSize, sampleRate, freq * 3.0);
                    e +=
                        (base * octaveWeight) +
                        (harmonic2 * octaveWeight * 0.24) +
                        (harmonic3 * octaveWeight * 0.10);
                }
                framePc[static_cast<size_t>(pc)] = std::log1p(e);
            }

            double total = 0.0;
            for (double v : framePc) total += v;
            if (total <= 1e-9) continue;

            for (double& v : framePc) v /= total;
            double peak = framePc[0];
            double entropy = 0.0;
            for (double p : framePc)
            {
                peak = std::max(peak, p);
                if (p > 1e-12) entropy -= p * std::log(p);
            }
            const double frameClarity = std::clamp(1.0 - (entropy / std::log(12.0)), 0.0, 1.0);
            if (frameClarity < 0.012 && peak < 0.16)
            {
                continue;
            }

            const double frameWeight = std::clamp((frameClarity * 0.70) + (peak * 0.62) + (rms * 0.26), 0.20, 1.34);

            for (size_t i = 0; i < bassChroma.size(); i++)
            {
                bassChroma[i] += std::sqrt(framePc[i]) * frameWeight;
            }
            used++;
        }

        if (used < 2) return false;

        double total = 0.0;
        for (double v : bassChroma) total += v;
        if (total <= 1e-9) return false;
        for (double& v : bassChroma) v /= total;

        CircularSmooth(bassChroma, 0.09);
        total = 0.0;
        for (double v : bassChroma) total += v;
        if (total <= 1e-9) return false;
        for (double& v : bassChroma) v /= total;

        double entropy = 0.0;
        for (double p : bassChroma)
        {
            if (p > 1e-12) entropy -= p * std::log(p);
        }
        bassClarity = std::clamp(1.0 - (entropy / std::log(12.0)), 0.0, 1.0);
        return true;
    }

    double ScoreProfile(const std::array<double, 12>& chroma, int root, const std::array<double, 12>& profile)
    {
        double dot = 0.0;
        double cn = 0.0;
        double pn = 0.0;
        for (int pc = 0; pc < 12; pc++)
        {
            double o = chroma[static_cast<size_t>(pc)];
            double e = profile[static_cast<size_t>((pc - root + 12) % 12)];
            dot += o * e;
            cn += o * o;
            pn += e * e;
        }
        double d = std::sqrt(cn) * std::sqrt(pn);
        return d <= 1e-9 ? 0.0 : dot / d;
    }

    double ScoreScaleMembership(const std::array<double, 12>& chroma, int root, const std::array<bool, 12>& mask)
    {
        double inScale = 0.0;
        double outScale = 0.0;
        int inCount = 0;
        int outCount = 0;

        for (int pc = 0; pc < 12; pc++)
        {
            int interval = (pc - root + 12) % 12;
            if (mask[static_cast<size_t>(interval)])
            {
                inScale += chroma[static_cast<size_t>(pc)];
                inCount++;
            }
            else
            {
                outScale += chroma[static_cast<size_t>(pc)];
                outCount++;
            }
        }

        double inAvg = inScale / std::max(1, inCount);
        double outAvg = outScale / std::max(1, outCount);
        return (inAvg * 1.35) - (outAvg * 0.90);
    }

    double ScoreTriad(const std::array<double, 12>& chroma, int root, bool isMajor)
    {
        int third = isMajor ? 4 : 3;
        int avoid = isMajor ? 3 : 4;

        double rootEnergy = std::sqrt(std::max(0.0, chroma[static_cast<size_t>(root)]));
        double thirdEnergy = std::sqrt(std::max(0.0, chroma[static_cast<size_t>((root + third) % 12)]));
        double fifthEnergy = std::sqrt(std::max(0.0, chroma[static_cast<size_t>((root + 7) % 12)]));
        double avoidEnergy = std::sqrt(std::max(0.0, chroma[static_cast<size_t>((root + avoid) % 12)]));

        return
            (rootEnergy * 0.46) +
            (thirdEnergy * 0.46) +
            (fifthEnergy * 0.20) -
            (avoidEnergy * 0.30);
    }

    double ScoreRootAnchor(const std::array<double, 12>& chroma, const std::array<double, 12>& bassChroma, int root, bool isMajor)
    {
        const int third = isMajor ? 4 : 3;
        const int avoid = isMajor ? 3 : 4;

        const double tonic = (std::sqrt(std::max(0.0, bassChroma[static_cast<size_t>(root)])) * 0.72) +
                             (std::sqrt(std::max(0.0, chroma[static_cast<size_t>(root)])) * 0.28);
        const double dominant = (std::sqrt(std::max(0.0, bassChroma[static_cast<size_t>((root + 7) % 12)])) * 0.60) +
                                (std::sqrt(std::max(0.0, chroma[static_cast<size_t>((root + 7) % 12)])) * 0.40);
        const double mediant = (std::sqrt(std::max(0.0, bassChroma[static_cast<size_t>((root + third) % 12)])) * 0.58) +
                               (std::sqrt(std::max(0.0, chroma[static_cast<size_t>((root + third) % 12)])) * 0.42);
        const double subdominant = (std::sqrt(std::max(0.0, bassChroma[static_cast<size_t>((root + 5) % 12)])) * 0.52) +
                                   (std::sqrt(std::max(0.0, chroma[static_cast<size_t>((root + 5) % 12)])) * 0.48);
        const double avoidTone = std::sqrt(std::max(0.0, bassChroma[static_cast<size_t>((root + avoid) % 12)]));

        const double anchor =
            (tonic * 0.50) +
            (dominant * 0.19) +
            (mediant * 0.17) +
            (subdominant * 0.09) -
            (avoidTone * 0.14);
        return std::clamp(anchor, 0.0, 1.0);
    }

    double ScoreModeCandidate(const std::array<double, 12>& chroma, const std::array<double, 12>& bassChroma, int root, bool isMajor)
    {
        const auto& profileA = isMajor ? kMajorProfile : kMinorProfile;
        const auto& profileB = isMajor ? kMajorTemperleyProfile : kMinorTemperleyProfile;
        const auto& mask = isMajor ? kMajorScaleMask : kMinorScaleMask;

        double profileScoreA = ScoreProfile(chroma, root, profileA);
        double profileScoreB = ScoreProfile(chroma, root, profileB);
        double membership = ScoreScaleMembership(chroma, root, mask);
        double triad = ScoreTriad(chroma, root, isMajor);

        double tonic = chroma[static_cast<size_t>(root)];
        double seventh = chroma[static_cast<size_t>((root + (isMajor ? 11 : 10)) % 12)];
        double bassRoot = std::sqrt(std::max(0.0, bassChroma[static_cast<size_t>(root)]));
        double bassFifth = std::sqrt(std::max(0.0, bassChroma[static_cast<size_t>((root + 7) % 12)]));
        double bassThird = std::sqrt(std::max(0.0, bassChroma[static_cast<size_t>((root + (isMajor ? 4 : 3)) % 12)]));
        double bassAvoid = std::sqrt(std::max(0.0, bassChroma[static_cast<size_t>((root + (isMajor ? 3 : 4)) % 12)]));

        double rootAnchor = ScoreRootAnchor(chroma, bassChroma, root, isMajor);

        return
            (profileScoreA * 0.33) +
            (profileScoreB * 0.20) +
            (membership * 0.15) +
            (triad * 0.30) +
            (tonic * 0.10) +
            (seventh * 0.06) +
            (bassRoot * 0.30) +
            (bassFifth * 0.10) +
            (bassThird * 0.13) +
            (rootAnchor * 0.24) -
            (bassAvoid * 0.10);
    }

    bool EstimateKeyScale(const std::array<double, 12>& chroma, const std::array<double, 12>& bassChroma, double tonalClarity, double bassClarity, int& key, int& scale, double& confidence)
    {
        key = 0;
        scale = 2;
        confidence = 0.0;

        std::array<double, 12> majorScores{};
        std::array<double, 12> minorScores{};
        std::array<double, 12> majorAnchors{};
        std::array<double, 12> minorAnchors{};

        double bestAll = -1e9;
        double secondAll = -1e9;
        int bestAllKey = 0;
        int bestAllScale = 0;

        double bestMajor = -1e9;
        double bestMinor = -1e9;
        int bestMajorKey = 0;
        int bestMinorKey = 0;

        for (int r = 0; r < 12; r++)
        {
            double maj = ScoreModeCandidate(chroma, bassChroma, r, true);
            majorScores[static_cast<size_t>(r)] = maj;
            majorAnchors[static_cast<size_t>(r)] = ScoreRootAnchor(chroma, bassChroma, r, true);

            if (maj > bestMajor)
            {
                bestMajor = maj;
                bestMajorKey = r;
            }

            if (maj > bestAll)
            {
                secondAll = bestAll;
                bestAll = maj;
                bestAllKey = r;
                bestAllScale = 0;
            }
            else if (maj > secondAll)
            {
                secondAll = maj;
            }

            double min = ScoreModeCandidate(chroma, bassChroma, r, false);
            minorScores[static_cast<size_t>(r)] = min;
            minorAnchors[static_cast<size_t>(r)] = ScoreRootAnchor(chroma, bassChroma, r, false);

            if (min > bestMinor)
            {
                bestMinor = min;
                bestMinorKey = r;
            }

            if (min > bestAll)
            {
                secondAll = bestAll;
                bestAll = min;
                bestAllKey = r;
                bestAllScale = 1;
            }
            else if (min > secondAll)
            {
                secondAll = min;
            }
        }

        double majorComposite = bestMajor + (majorAnchors[static_cast<size_t>(bestMajorKey)] * 0.22);
        double minorComposite = bestMinor + (minorAnchors[static_cast<size_t>(bestMinorKey)] * 0.22);
        int bestKey = majorComposite >= minorComposite ? bestMajorKey : bestMinorKey;
        int bestScale = majorComposite >= minorComposite ? 0 : 1;

        double selectedModeScore = bestScale == 0
            ? majorScores[static_cast<size_t>(bestKey)]
            : minorScores[static_cast<size_t>(bestKey)];
        if (bestAll > (selectedModeScore + 0.030))
        {
            // Keep global winner when it is clearly above mode-composite pick.
            bestKey = bestAllKey;
            bestScale = bestAllScale;
        }

        double majorThird = chroma[static_cast<size_t>((bestKey + 4) % 12)];
        double minorThird = chroma[static_cast<size_t>((bestKey + 3) % 12)];
        double majorSeventh = chroma[static_cast<size_t>((bestKey + 11) % 12)];
        double minorSeventh = chroma[static_cast<size_t>((bestKey + 10) % 12)];
        double bassMajorThird = bassChroma[static_cast<size_t>((bestKey + 4) % 12)];
        double bassMinorThird = bassChroma[static_cast<size_t>((bestKey + 3) % 12)];
        double modeEvidence =
            ((majorThird - minorThird) * 0.70) +
            ((majorSeventh - minorSeventh) * 0.15) +
            ((bassMajorThird - bassMinorThird) * 0.40);
        if (modeEvidence > 0.007 && bestScale != 0)
        {
            bestScale = 0;
        }
        else if (modeEvidence < -0.007 && bestScale != 1)
        {
            bestScale = 1;
        }

        int bassDominantRoot = 0;
        double bassDominant = (bassChroma[0] * 0.72) + (chroma[0] * 0.28);
        for (int i = 1; i < 12; i++)
        {
            double blended = (bassChroma[static_cast<size_t>(i)] * 0.72) + (chroma[static_cast<size_t>(i)] * 0.28);
            if (blended > bassDominant)
            {
                bassDominant = blended;
                bassDominantRoot = i;
            }
        }

        bool selectedMajor = bestScale == 0;
        selectedModeScore = selectedMajor ? majorScores[static_cast<size_t>(bestKey)] : minorScores[static_cast<size_t>(bestKey)];
        double selectedAnchor = selectedMajor
            ? majorAnchors[static_cast<size_t>(bestKey)]
            : minorAnchors[static_cast<size_t>(bestKey)];
        if (bassDominantRoot != bestKey)
        {
            double bassMajScore = majorScores[static_cast<size_t>(bassDominantRoot)];
            double bassMinScore = minorScores[static_cast<size_t>(bassDominantRoot)];
            int bassMode = bassMajScore >= bassMinScore ? 0 : 1;
            double bassCandidateScore = bassMode == 0 ? bassMajScore : bassMinScore;
            double bassCandidateAnchor = bassMode == 0
                ? majorAnchors[static_cast<size_t>(bassDominantRoot)]
                : minorAnchors[static_cast<size_t>(bassDominantRoot)];
            bool nearCompetitive = bassCandidateScore >= (selectedModeScore - 0.020);
            bool strongerAnchor = bassCandidateAnchor >= (selectedAnchor + 0.015);
            bool strongBassShift = bassDominant >
                (((bassChroma[static_cast<size_t>(bestKey)] * 0.72) + (chroma[static_cast<size_t>(bestKey)] * 0.28)) + 0.010);
            if (tonalClarity > 0.024 && bassClarity > 0.058 && nearCompetitive && strongerAnchor && strongBassShift)
            {
                bestKey = bassDominantRoot;
                bestScale = bassMode;
                selectedMajor = bestScale == 0;
                selectedModeScore = selectedMajor ? majorScores[static_cast<size_t>(bestKey)] : minorScores[static_cast<size_t>(bestKey)];
            }
        }

        double oppositeModeScore = selectedMajor ? minorScores[static_cast<size_t>(bestKey)] : majorScores[static_cast<size_t>(bestKey)];
        double modeGap = std::max(0.0, selectedModeScore - oppositeModeScore);
        double sep = std::max(0.0, bestAll - secondAll);
        double rootBass = bassChroma[static_cast<size_t>(bestKey)];
        double rootAnchor = selectedMajor
            ? majorAnchors[static_cast<size_t>(bestKey)]
            : minorAnchors[static_cast<size_t>(bestKey)];
        confidence = std::clamp(
            (sep * 1.70) +
            (tonalClarity * 0.38) +
            (modeGap * 0.64) +
            (std::abs(modeEvidence) * 0.38) +
            (bassClarity * 0.22) +
            (rootBass * 0.30) +
            (rootAnchor * 0.22), 0.0, 1.0);
        key = bestKey;
        scale = bestScale;

        bool veryUnclear = tonalClarity < 0.010 && bassClarity < 0.030 && sep < 0.0032 && modeGap < 0.0016;
        bool veryLowConfidence = confidence < 0.040 && sep < 0.0065 && std::abs(modeEvidence) < 0.005;
        if (veryUnclear || veryLowConfidence)
        {
            int dom = 0;
            double maxV = (chroma[0] * 0.72) + (bassChroma[0] * 0.28);
            for (int i = 1; i < 12; i++)
            {
                double blended = (chroma[static_cast<size_t>(i)] * 0.72) + (bassChroma[static_cast<size_t>(i)] * 0.28);
                if (blended > maxV)
                {
                    maxV = blended;
                    dom = i;
                }
            }
            key = dom;
            scale = 2;
            confidence = std::min(confidence, 0.55);
        }
        else if (tonalClarity < 0.024 || sep < 0.0065 || modeGap < 0.0024 || confidence < 0.078)
        {
            // Keep tonal mode (Major/Minor) in ambiguous mixes, but mark confidence lower.
            confidence = std::min(confidence, 0.48);
        }
        return true;
    }

    bool AnalyzeKeyScaleFromSamples(
        const std::vector<float>& samples,
        int sampleRate,
        int& keyIndex,
        int& scaleIndex,
        double& keyConfidence)
    {
        const std::vector<float> harmonicView = BuildHarmonicSignal(samples, sampleRate);
        const std::vector<float>& analysisView = harmonicView.empty() ? samples : harmonicView;
        const double tuningCents = EstimateGlobalTuningCents(analysisView, sampleRate);

        std::array<double, 12> chroma{};
        double tonalClarity = 0.0;
        if (!ExtractChroma(analysisView, sampleRate, tuningCents, chroma, tonalClarity))
        {
            return false;
        }

        std::array<double, 12> bassChroma{};
        double bassClarity = 0.0;
        if (!ExtractBassChroma(analysisView, sampleRate, tuningCents, bassChroma, bassClarity))
        {
            bassChroma = chroma;
            bassClarity = tonalClarity * 0.55;
        }

        return EstimateKeyScale(chroma, bassChroma, tonalClarity, bassClarity, keyIndex, scaleIndex, keyConfidence);
    }

    DetectionResult AnalyzeFile(const std::string& path)
    {
        DetectionResult out;
        std::vector<float> mono;
        int sampleRate = 0;
        std::string err;
        if (!LoadWavMono(path, mono, sampleRate, err))
        {
            out.message = err;
            return out;
        }

        double tempoConf = 0.0;
        int bpm = EstimateTempo(mono, sampleRate, tempoConf);
        if (bpm <= 0)
        {
            out.message = "tempo not found";
            return out;
        }

        int fullKey = 0;
        int fullScale = 2;
        double fullConf = 0.0;
        if (!AnalyzeKeyScaleFromSamples(mono, sampleRate, fullKey, fullScale, fullConf))
        {
            out.message = "key not found";
            return out;
        }

        struct VoteBucket
        {
            double weight = 0.0;
            double confidenceWeighted = 0.0;
            int hits = 0;
        };

        std::array<VoteBucket, 36> buckets{};
        auto addVote = [&](int key, int scale, double confidence, double recencyWeight)
        {
            int k = std::clamp(key, 0, 11);
            int s = std::clamp(scale, 0, 2);

            double weight = std::max(0.05, confidence) * std::clamp(recencyWeight, 0.3, 1.0);
            if (s == 2 && confidence < 0.50)
            {
                // Reduce accidental Chromatic domination in noisy windows.
                weight *= 0.62;
            }

            int idx = (s * 12) + k;
            buckets[static_cast<size_t>(idx)].weight += weight;
            buckets[static_cast<size_t>(idx)].confidenceWeighted += confidence * weight;
            buckets[static_cast<size_t>(idx)].hits += 1;
        };

        addVote(fullKey, fullScale, fullConf, 0.92);

        const int minSegmentSamples = sampleRate * 4;
        const int windowSamples = std::min(static_cast<int>(mono.size()), sampleRate * 9);
        const int stepSamples = std::max(sampleRate * 3, sampleRate);
        const int maxWindows = 5;

        if (windowSamples >= minSegmentSamples)
        {
            const int totalSamples = static_cast<int>(mono.size());
            for (int w = 0; w < maxWindows; w++)
            {
                int end = totalSamples - (w * stepSamples);
                if (end <= minSegmentSamples) break;

                int start = std::max(0, end - windowSamples);
                int length = end - start;
                if (length < minSegmentSamples) continue;

                std::vector<float> segment(
                    mono.begin() + static_cast<std::ptrdiff_t>(start),
                    mono.begin() + static_cast<std::ptrdiff_t>(end));

                int segKey = 0;
                int segScale = 2;
                double segConf = 0.0;
                if (AnalyzeKeyScaleFromSamples(segment, sampleRate, segKey, segScale, segConf))
                {
                    double recency = std::clamp(1.0 - (w * 0.13), 0.52, 1.0);
                    addVote(segKey, segScale, segConf, recency);
                }

                if (start == 0) break;
            }
        }

        // Add one center-window vote to reduce end-of-song bias.
        const int totalSamples = static_cast<int>(mono.size());
        if (windowSamples >= minSegmentSamples && totalSamples > (windowSamples + sampleRate))
        {
            const int midStart = std::max(0, (totalSamples / 2) - (windowSamples / 2));
            const int midEnd = std::min(totalSamples, midStart + windowSamples);
            if ((midEnd - midStart) >= minSegmentSamples)
            {
                std::vector<float> centerSegment(
                    mono.begin() + static_cast<std::ptrdiff_t>(midStart),
                    mono.begin() + static_cast<std::ptrdiff_t>(midEnd));
                int segKey = 0;
                int segScale = 2;
                double segConf = 0.0;
                if (AnalyzeKeyScaleFromSamples(centerSegment, sampleRate, segKey, segScale, segConf))
                {
                    addVote(segKey, segScale, segConf, 0.74);
                }
            }
        }

        // Add an intro-window vote to better resolve songs whose tonal center is established early.
        if (windowSamples >= minSegmentSamples && totalSamples > (windowSamples + sampleRate))
        {
            const int introStart = 0;
            const int introEnd = std::min(totalSamples, windowSamples);
            if ((introEnd - introStart) >= minSegmentSamples)
            {
                std::vector<float> introSegment(
                    mono.begin() + static_cast<std::ptrdiff_t>(introStart),
                    mono.begin() + static_cast<std::ptrdiff_t>(introEnd));
                int segKey = 0;
                int segScale = 2;
                double segConf = 0.0;
                if (AnalyzeKeyScaleFromSamples(introSegment, sampleRate, segKey, segScale, segConf))
                {
                    addVote(segKey, segScale, segConf, 0.63);
                }
            }
        }

        int bestIdx = -1;
        int secondIdx = -1;
        double bestWeight = -1.0;
        double secondWeight = -1.0;
        for (int i = 0; i < static_cast<int>(buckets.size()); i++)
        {
            double weight = buckets[static_cast<size_t>(i)].weight;
            if (weight <= 0.0) continue;

            if (weight > bestWeight)
            {
                secondWeight = bestWeight;
                secondIdx = bestIdx;
                bestWeight = weight;
                bestIdx = i;
            }
            else if (weight > secondWeight)
            {
                secondWeight = weight;
                secondIdx = i;
            }
        }

        if (bestIdx < 0)
        {
            out.message = "key vote failed";
            return out;
        }

        // Prefer tonal mode if close to chromatic score.
        int bestScaleIdx = bestIdx / 12;
        if (bestScaleIdx == 2)
        {
            int bestTonalIdx = -1;
            double bestTonalWeight = -1.0;
            for (int i = 0; i < 24; i++)
            {
                double weight = buckets[static_cast<size_t>(i)].weight;
                if (weight > bestTonalWeight)
                {
                    bestTonalWeight = weight;
                    bestTonalIdx = i;
                }
            }

            if (bestTonalIdx >= 0 && bestTonalWeight >= (bestWeight * 0.78))
            {
                secondWeight = bestWeight;
                secondIdx = bestIdx;
                bestWeight = bestTonalWeight;
                bestIdx = bestTonalIdx;
            }
        }

        const VoteBucket& chosen = buckets[static_cast<size_t>(bestIdx)];
        int keyIndex = bestIdx % 12;
        int scaleIndex = bestIdx / 12;
        double avgConf = chosen.weight <= 1e-9
            ? 0.0
            : (chosen.confidenceWeighted / chosen.weight);
        double dominance = bestWeight <= 1e-9
            ? 0.0
            : std::clamp((bestWeight - std::max(0.0, secondWeight)) / bestWeight, 0.0, 1.0);
        double keyConf = std::clamp((avgConf * 0.74) + (dominance * 0.26), 0.0, 1.0);

        // If voting has too little support, bias back to the full-window estimate.
        if (chosen.hits <= 1 && keyConf < (fullConf * 0.92))
        {
            keyIndex = fullKey;
            scaleIndex = fullScale;
            keyConf = std::max(keyConf, fullConf * 0.90);
        }

        out.success = true;
        out.bpm = bpm;
        out.keyIndex = keyIndex;
        out.scaleIndex = scaleIndex;
        out.confidence = std::clamp((keyConf * 0.94) + (tempoConf * 0.06), 0.0, 1.0);
        out.message = "ok";
        return out;
    }

    std::string Handle(const std::string& line, bool& quit)
    {
        quit = false;
        if (line == "PING") return "PONG";
        if (line == "QUIT")
        {
            quit = true;
            return "BYE";
        }

        if (line.rfind("ANALYZE|", 0) != 0)
        {
            return "ERR|unknown command";
        }

        std::string path = line.substr(8);
        if (!path.empty() && path.front() == '"' && path.back() == '"' && path.size() >= 2)
        {
            path = path.substr(1, path.size() - 2);
        }

        DetectionResult r = AnalyzeFile(path);
        if (!r.success)
        {
            return "ERR|" + r.message;
        }

        std::ostringstream oss;
        oss.setf(std::ios::fixed);
        oss.precision(3);
        oss << "OK|" << r.bpm << "|" << r.keyIndex << "|" << r.scaleIndex << "|" << r.confidence;
        return oss.str();
    }
}

int main()
{
    std::ios::sync_with_stdio(false);
    std::cin.tie(nullptr);

    std::string line;
    while (std::getline(std::cin, line))
    {
        bool quit = false;
        std::string resp = Handle(line, quit);
        std::cout << resp << '\n' << std::flush;
        if (quit) break;
    }
    return 0;
}
