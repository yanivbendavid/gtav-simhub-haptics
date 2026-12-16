using System;
using System.Collections.Generic;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace GTAVHaptics
{
    /// <summary>
    /// Reads the rumble the game sends, from the shared memory the XInput proxy DLL
    /// (game folder) writes: "Local\GTAVHaptics". No SimHub types here.
    /// </summary>
    public sealed class RumbleLink : IDisposable
    {
        public const string MapName = "Local\\GTAVHaptics";
        const uint Magic = 0x31485647;   // 'GVH1'
        const int Ring = 256;
        // header field offsets (see game\xinput_proxy.c, pack 4)
        const int OffMagic = 0, OffPid = 8, OffHeartbeat = 12, OffSetCalls = 16, OffCapsCalls = 20,
                  OffFake = 24, OffLeft = 28, OffRight = 32, OffTestSeq = 36, OffWriteIndex = 40, OffRing = 64;
        const int EntrySize = 16;
        const int TotalSize = OffRing + Ring * EntrySize + 64;

        public struct Sample { public uint Tick; public double Left, Right; public bool Test; }

        MemoryMappedFile _mmf;
        MemoryMappedViewAccessor _view;
        uint _pid;
        long _read = -1;
        int _lastHeartbeat;
        DateTime _lastBeatUtc = DateTime.MinValue;
        DateTime _nextOpenTry = DateTime.MinValue;

        public bool Connected => _view != null;
        /// <summary>The game is running with the proxy loaded (heartbeat seen in the last 2 s).</summary>
        public bool Alive => _view != null && (DateTime.UtcNow - _lastBeatUtc).TotalSeconds < 2;
        public int SetStateCalls { get; private set; }
        public int CapsCalls { get; private set; }
        public bool FakeController { get; private set; }
        public double Left { get; private set; }
        public double Right { get; private set; }

        /// <summary>Read everything new since the last call. Returns false when the game isn't there.</summary>
        public bool Poll(List<Sample> into)
        {
            if (_view == null && !TryOpen()) return false;
            try
            {
                if (_view.ReadUInt32(OffMagic) != Magic) return false;
                uint pid = _view.ReadUInt32(OffPid);
                int beat = _view.ReadInt32(OffHeartbeat);
                if (beat != _lastHeartbeat) { _lastHeartbeat = beat; _lastBeatUtc = DateTime.UtcNow; }
                SetStateCalls = _view.ReadInt32(OffSetCalls);
                CapsCalls = _view.ReadInt32(OffCapsCalls);
                FakeController = _view.ReadInt32(OffFake) != 0;
                Left = _view.ReadInt32(OffLeft) / 65535.0;
                Right = _view.ReadInt32(OffRight) / 65535.0;
                long written = (uint)_view.ReadInt32(OffWriteIndex);

                if (pid != _pid || _read < 0 || written < _read)
                {
                    // first look, or the game was restarted: start from now
                    _pid = pid;
                    _read = written;
                    return true;
                }
                if (written - _read > Ring) _read = written - Ring;   // fell behind: keep the newest
                for (; _read < written; _read++)
                {
                    int off = OffRing + (int)(_read % Ring) * EntrySize;
                    uint seq = _view.ReadUInt32(off);
                    if (seq != (uint)(_read + 1)) break;               // being written: next poll
                    into.Add(new Sample
                    {
                        Tick = _view.ReadUInt32(off + 4),
                        Left = _view.ReadUInt16(off + 8) / 65535.0,
                        Right = _view.ReadUInt16(off + 10) / 65535.0,
                        Test = (_view.ReadUInt32(off + 12) & 1) != 0,
                    });
                }
                return true;
            }
            catch { Close(); return false; }
        }

        bool TryOpen()
        {
            if (DateTime.UtcNow < _nextOpenTry) return false;
            _nextOpenTry = DateTime.UtcNow.AddSeconds(1);
            try
            {
                _mmf = MemoryMappedFile.OpenExisting(MapName, MemoryMappedFileRights.Read);
                _view = _mmf.CreateViewAccessor(0, TotalSize, MemoryMappedFileAccess.Read);
                _read = -1;
                return true;
            }
            catch { Close(); return false; }
        }

        void Close()
        {
            try { _view?.Dispose(); } catch { }
            try { _mmf?.Dispose(); } catch { }
            _view = null; _mmf = null;
        }

        public void Dispose() => Close();
    }

    /// <summary>
    /// Turns the stream of rumble changes into short events: a fast rise of the motors is
    /// a shot (light motor leads) or an impact (heavy motor leads).
    /// </summary>
    public sealed class OnsetDetector
    {
        public double Threshold = 0.15;   // ignore rumble below this
        public double ShotShare = 0.55;   // light-motor share above this = shot
        public int MinGapMs = 45;

        double _prev;
        uint _lastTick;
        bool _hasLast;

        public struct Onset { public string Kind; public double Intensity, Left, Right; }

        public Onset? Feed(RumbleLink.Sample s)
        {
            double peak = Math.Max(s.Left, s.Right);
            double prev = _prev;
            _prev = peak;
            if (peak < Threshold) return null;
            bool rise = prev < Threshold * 0.7 || peak - prev > 0.3;
            if (!rise) return null;
            if (_hasLast && unchecked(s.Tick - _lastTick) < MinGapMs) return null;
            _lastTick = s.Tick; _hasLast = true;
            double share = s.Right / Math.Max(1e-6, s.Left + s.Right);
            return new Onset { Kind = share > ShotShare ? "shot" : "impact", Intensity = peak, Left = s.Left, Right = s.Right };
        }
    }
}
