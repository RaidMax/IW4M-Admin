using System;
using System.Collections.Generic;
using System.Linq;

namespace SharedLibraryCore.Helpers;

public class ServerLatencyMetrics(double alpha = 0.3)
{
    private readonly Lock _lock = new();
    private readonly double _alpha = Math.Clamp(alpha, 0.01, 1.0);
    private int _rconSampleCount;
    private double _rconRtt;
    private const int MinRconSamples = 3;

    private const int LogIngestWindowSize = 60;
    private const int MinLogIngestSamples = 10;
    private readonly Queue<double> _logIngestSamples = new(LogIngestWindowSize);

    /// <summary>
    /// EMA-smoothed RCON round-trip time in milliseconds (two-way).
    /// Returns null until at least <see cref="MinRconSamples"/> samples are collected.
    /// </summary>
    public double? RconRoundTripMs
    {
        get
        {
            lock (_lock)
            {
                return _rconSampleCount >= MinRconSamples ? _rconRtt : null;
            }
        }
    }

    /// <summary>
    /// Median time in milliseconds from the game writing a line to its log until it is parsed, without the RCon part.
    /// Needs the GSC and at least <see cref="MinLogIngestSamples"/> samples, and is null until then.
    /// </summary>
    public double? GameLogIngestMs
    {
        get
        {
            lock (_lock)
            {
                if (_logIngestSamples.Count < MinLogIngestSamples)
                {
                    return null;
                }

                var sorted = _logIngestSamples.OrderBy(v => v).ToArray();
                var mid = sorted.Length / 2;
                return sorted.Length % 2 == 1
                    ? sorted[mid]
                    : (sorted[mid - 1] + sorted[mid]) / 2.0;
            }
        }
    }

    /// <summary>
    /// Timestamp of the most recent RCON RTT sample.
    /// </summary>
    public DateTime? LastRconSample { get; private set; }

    /// <summary>
    /// Timestamp of the most recent log probe sample.
    /// </summary>
    public DateTime? LastLogProbeSample { get; private set; }

    public void RecordRconRtt(double rttMs)
    {
        if (rttMs < 0)
        {
            return;
        }

        lock (_lock)
        {
            if (_rconSampleCount == 0)
            {
                _rconRtt = rttMs;
            }
            else
            {
                _rconRtt = _alpha * rttMs + (1 - _alpha) * _rconRtt;
            }

            _rconSampleCount++;
            LastRconSample = DateTime.UtcNow;
        }
    }

    public void RecordLogProbeLatency(double pipelineMs)
    {
        if (pipelineMs < 0)
        {
            return;
        }

        lock (_lock)
        {
            _logIngestSamples.Enqueue(pipelineMs);
            while (_logIngestSamples.Count > LogIngestWindowSize)
            {
                _logIngestSamples.Dequeue();
            }
            LastLogProbeSample = DateTime.UtcNow;
        }
    }
}
