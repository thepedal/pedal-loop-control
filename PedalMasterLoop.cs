// Pedal Master Loop - ReBuzz managed control machine.
//
// Loops each section of the song a set number of times, then plays straight
// on into the next one. It does this by moving the song's own loop markers,
// so every machine in the sequence follows.
//
// Seamless hand-over (checked against ReBuzz SongCore.cs, commit ced8a01):
//   - SongCore.UpdatePlayPosition wraps to LoopStart when the position reaches
//     LoopEnd.
//   - The LoopStart setter jumps the play position if it is below the new
//     start, and the LoopEnd setter jumps it if it is at or past the new end.
// So on the final pass only LoopEnd moves (out to the end of the next
// section). LoopStart follows after playback has crossed over. Going back to
// the start is the mirror image: LoopStart drops to the song start first, and
// LoopEnd shrinks after the wrap.
//
// Both setters raise PropertyChanged synchronously, and the toolbar and
// sequence editor listen, so they are only ever called on the UI thread.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using Buzz.MachineInterface;
using BuzzGUI.Common;
using BuzzGUI.Interfaces;

namespace Pedal.MasterLoop
{
    /// <summary>Saved with the song (XML-serialised by ReBuzz).</summary>
    public class MasterLoopState
    {
        public int Version = 1;
        public int SongStart = 0;
        public int SectionLen = 256;
        public int SectionCount = 1;
        public int[] Repeats = new int[0];
        public string[] Labels = new string[0];
        public string ReferenceMachine = "";
    }

    [MachineDecl(Name = "Pedal Master Loop", ShortName = "MLoop", Author = "thepedal")]
    public class MasterLoopMachine : IBuzzMachine
    {
        internal const string Version = "1.2.0";

        readonly IBuzzMachineHost _host;
        readonly LoopEngine _engine = new LoopEngine();
        readonly string[] _labels = new string[LoopEngine.MaxSections];

        volatile bool _layoutKnown;      // false until state is loaded or read from the song
        volatile string _refMachine = "";
        int _applyPending;
        volatile int _blockedPos = -1;
        int _layoutVersion;

        bool _lastNext, _lastOneMore, _lastToStart;

        public MasterLoopMachine(IBuzzMachineHost host)
        {
            _host = host;
            for (int i = 0; i < _labels.Length; i++) _labels[i] = "";
        }

        // ── Parameters. This list is frozen: the song loader restores it by ──
        // ── position (DrumGrid notes §12). New settings go in MachineState. ──

        [ParameterDecl(Name = "Enable", DefValue = true,
            Description = "On: the machine moves the song loop. Off: the loop is left alone.")]
        public bool Enable { get => _engine.Enabled; set => _engine.Enabled = value; }

        [ParameterDecl(Name = "Hold", DefValue = false,
            Description = "Stay on the current section until switched off.")]
        public bool Hold { get => _engine.Hold; set => _engine.Hold = value; }

        [ParameterDecl(Name = "Next", DefValue = false,
            Description = "0 to 1: leave the current section at the end of this pass.")]
        public bool Next
        {
            get => _lastNext;
            set { if (value && !_lastNext) _engine.RequestNext(); _lastNext = value; }
        }

        [ParameterDecl(Name = "One More", DefValue = false,
            Description = "0 to 1: add one pass to this section, or cancel a queued Next / To Start.")]
        public bool OneMore
        {
            get => _lastOneMore;
            set { if (value && !_lastOneMore) _engine.RequestOneMore(); _lastOneMore = value; }
        }

        [ParameterDecl(Name = "To Start", DefValue = false,
            Description = "0 to 1: go back to the first section at the end of this pass.")]
        public bool ToStart
        {
            get => _lastToStart;
            set { if (value && !_lastToStart) _engine.RequestToStart(); _lastToStart = value; }
        }

        [ParameterDecl(Name = "At End", DefValue = 0,
            ValueDescriptions = new[] { "Hold last", "Back to start" },
            Description = "What happens when the last section has played its repeats.")]
        public int AtEnd { get => _engine.AtEnd; set => _engine.AtEnd = value; }

        // ── Readouts (v1.2.0). The machine writes these itself, see PublishReadouts; ──
        // ── whatever anyone else writes is put right on the next Work(). They are     ──
        // ── stateless, so ReBuzz does not save them with the song or show them in the ──
        // ── parameter window. Pedal OSC Data sends value / MaxValue, so the ranges    ──
        // ── are part of the wire format: do not change them.                          ──

        [ParameterDecl(Name = "Section", IsStateless = true, MinValue = 0, MaxValue = LoopEngine.MaxSections, DefValue = 0,
            Description = "Readout: section under the play position, from 1. 0 = outside the range.")]
        public int Section { get => _outSection; set { } }

        [ParameterDecl(Name = "Pass", IsStateless = true, MinValue = 0, MaxValue = MaxPass, DefValue = 0,
            Description = "Readout: pass of this section, from 1. 0 = not looping.")]
        public int Pass { get => _outPass; set { } }

        [ParameterDecl(Name = "Passes", IsStateless = true, MinValue = 0, MaxValue = MaxPass, DefValue = 0,
            Description = "Readout: passes this section will play. 0 = no limit, or not looping.")]
        public int Passes { get => _outPasses; set { } }

        [ParameterDecl(Name = "Status", IsStateless = true, MinValue = 0, MaxValue = 4, DefValue = 0,
            Description = "Readout: 0 idle, 1 looping, 2 last pass before the next section, 3 last pass before going back to the start, 4 held.")]
        public int Status { get => _outStatus; set { } }

        const int MaxPass = 1024;
        volatile int _outSection, _outPass, _outPasses, _outStatus;
        IParameter _pSection, _pPass, _pPasses, _pStatus;      // audio thread only, after the first lookup

        public string DescribeValue(IParameter parameter, int value)
        {
            if (parameter == null) return null;
            switch (parameter.Name)
            {
                case "Enable":
                case "Hold": return value != 0 ? "On" : "Off";
                case "Next":
                case "One More":
                case "To Start": return value != 0 ? "Fired" : "Ready";
                default: return null;
            }
        }

        // ── Audio thread ──────────────────────────────────────────────────────

        public void Work()
        {
            IBuzz buzz;
            ISong song;
            try
            {
                buzz = Global.Buzz;
                song = buzz?.Song;
            }
            catch { return; }
            if (song == null) return;

            bool playing = buzz.Playing;
            int pos = song.PlayPosition;

            if (!_layoutKnown)
            {
                // New machine: take the range from the song's loop, once, while stopped.
                if (playing) { PublishReadouts(-1); return; }
                AdoptRange(song.LoopStart, song.LoopEnd);
            }

            _engine.Step(pos, playing);
            PublishReadouts(pos);

            if (!_engine.Steering && !_engine.RestorePending) return;

            int ws = _engine.WantStart, we = _engine.WantEnd;
            if (song.LoopStart == ws && song.LoopEnd == we)
            {
                _engine.RestorePending = false;
                _blockedPos = -1;
                return;
            }

            if (pos == _blockedPos) return;      // last attempt was refused at this tick
            if (Interlocked.CompareExchange(ref _applyPending, 1, 0) != 0) return;

            var disp = Application.Current?.Dispatcher;
            if (disp == null) { Volatile.Write(ref _applyPending, 0); return; }
            disp.BeginInvoke((Action)ApplyLoopOnUiThread);
        }

        /// <summary>Copy the engine's state into the readout parameters. A value is written only when
        /// it differs from what the parameter holds now, which is a few times per section.</summary>
        void PublishReadouts(int pos)
        {
            try
            {
                if (_pStatus == null && !FindReadouts()) return;

                int start = _engine.SongStart;
                _outSection = pos >= start && pos < _engine.SongEnd ? (pos - start) / _engine.SectionLen + 1 : 0;
                _outPass = Math.Min(_engine.Pass, MaxPass);
                _outPasses = Math.Min(_engine.PassesPlanned, MaxPass);
                _outStatus = (int)_engine.Phase;

                Put(_pSection, _outSection);
                Put(_pPasses, _outPasses);
                Put(_pPass, _outPass);
                Put(_pStatus, _outStatus);
            }
            catch { }
        }

        static void Put(IParameter p, int value)
        {
            if (p.GetValue(0) == value) return;
            p.SetValue(1 << 16, value);                         // 1 << 16: do not record it
            if (p.GetValue(0) != value) p.SetValue(0, value);   // older builds: no flag
        }

        bool FindReadouts()
        {
            var m = _host.Machine;
            if (m == null || m.ParameterGroups.Count < 2) return false;
            var ps = m.ParameterGroups[1].Parameters;           // allocates, so only until found
            _pSection = ps.FirstOrDefault(x => x.Name == "Section");
            _pPass = ps.FirstOrDefault(x => x.Name == "Pass");
            _pPasses = ps.FirstOrDefault(x => x.Name == "Passes");
            var status = ps.FirstOrDefault(x => x.Name == "Status");
            if (_pSection == null || _pPass == null || _pPasses == null) return false;
            _pStatus = status;
            return status != null;
        }

        // ── UI thread ─────────────────────────────────────────────────────────

        void ApplyLoopOnUiThread()
        {
            try
            {
                var buzz = Global.Buzz;
                var song = buzz?.Song;
                if (song == null) return;

                // Read the targets now, not when the call was queued.
                int ws = _engine.WantStart, we = _engine.WantEnd;
                if (we <= ws) return;
                if (!_engine.Steering && !_engine.RestorePending) return;

                bool playing = buzz.Playing;
                int pos = song.PlayPosition;
                bool blocked = false;

                // Never make a change that would jump the play position:
                // growing the end and lowering the start are always safe.
                if (song.LoopEnd != we)
                {
                    if (!playing || we > song.LoopEnd || pos < we) song.LoopEnd = we;
                    else blocked = true;
                }
                if (song.LoopStart != ws)
                {
                    if (!playing || ws < song.LoopStart || pos >= ws) song.LoopStart = ws;
                    else blocked = true;
                }
                _blockedPos = blocked ? pos : -1;
            }
            catch { }
            finally { Volatile.Write(ref _applyPending, 0); }
        }

        void AdoptRange(int loopStart, int loopEnd)
        {
            int len = _engine.SectionLen;
            int span = Math.Max(len, loopEnd - loopStart);
            int count = (span + len - 1) / len;
            _engine.SetLayout(loopStart, len, count);
            _layoutKnown = true;
            Interlocked.Increment(ref _layoutVersion);
        }

        // ── API for the GUI (UI thread) ───────────────────────────────────────

        internal LoopEngine Engine => _engine;
        internal int LayoutVersion => Volatile.Read(ref _layoutVersion);
        internal string ReferenceMachine { get => _refMachine; set => _refMachine = value ?? ""; }

        internal string GetLabel(int i) { return (uint)i < _labels.Length ? _labels[i] : ""; }
        internal void SetLabel(int i, string s) { if ((uint)i < _labels.Length) _labels[i] = s ?? ""; }

        internal void SetLayout(int songStart, int sectionLen, int sectionCount)
        {
            _engine.SetLayout(songStart, sectionLen, sectionCount);
            _layoutKnown = true;
            Interlocked.Increment(ref _layoutVersion);
        }

        /// <summary>Re-read the range from the song's loop markers. Refused while steering.</summary>
        internal bool ReadRangeFromSong()
        {
            if (_engine.Steering || _engine.RestorePending) return false;
            var song = Global.Buzz?.Song;
            if (song == null) return false;
            AdoptRange(song.LoopStart, song.LoopEnd);
            return true;
        }

        static int SectionAt(LoopEngine e, int pos)
        {
            if (pos < e.SongStart || pos >= e.SongEnd) return 0;
            return (pos - e.SongStart) / Math.Max(1, e.SectionLen);
        }

        /// <summary>Section under the play position, or -1 if it is outside the range.</summary>
        internal int CuedSection()
        {
            int pos = _engine.Position;
            if (pos < _engine.SongStart || pos >= _engine.SongEnd) return -1;
            return SectionAt(_engine, pos);
        }

        /// <summary>Play from the first tick of the section under the play position.
        /// Same two calls as the sequence editor's F6 (PlayCursor): set the position,
        /// then start. While playing, it restarts the current section on the next tick.</summary>
        internal void PlayFromSectionStart()
        {
            try
            {
                var buzz = Global.Buzz;
                var song = buzz?.Song;
                if (song == null) return;
                int sec = SectionAt(_engine, song.PlayPosition);
                if (buzz.Playing) _engine.RequestRestart();
                song.PlayPosition = _engine.SectionStart(sec);
                buzz.Playing = true;
            }
            catch { }
        }

        internal void StopPlayback()
        {
            try { var buzz = Global.Buzz; if (buzz != null) buzz.Playing = false; }
            catch { }
        }

        /// <summary>While stopped, move the play position to the start of a section.</summary>
        internal bool CueSection(int section)
        {
            try
            {
                var buzz = Global.Buzz;
                var song = buzz?.Song;
                if (song == null || buzz.Playing) return false;
                if (section < 0 || section >= _engine.SectionCount) return false;
                song.PlayPosition = _engine.SectionStart(section);
                return true;
            }
            catch { return false; }
        }

        /// <summary>Write one of this machine's own parameters without recording it (Core §45).</summary>
        internal void SetOwnParameter(string name, int value)
        {
            try
            {
                var m = _host.Machine;
                if (m == null) return;
                var p = m.ParameterGroups[1].Parameters.FirstOrDefault(x => x.Name == name);
                if (p == null) return;
                p.SetValue(1 << 16, value);
                if (p.GetValue(0) != value) p.SetValue(0, value);   // older builds: no flag
            }
            catch { }
        }

        // ── Song state ────────────────────────────────────────────────────────

        public MasterLoopState MachineState
        {
            get
            {
                int n = _engine.SectionCount;
                var s = new MasterLoopState
                {
                    SongStart = _engine.SongStart,
                    SectionLen = _engine.SectionLen,
                    SectionCount = n,
                    Repeats = new int[n],
                    Labels = new string[n],
                    ReferenceMachine = _refMachine
                };
                for (int i = 0; i < n; i++)
                {
                    s.Repeats[i] = _engine.GetRepeats(i);
                    s.Labels[i] = _labels[i] ?? "";
                }
                return s;
            }
            set
            {
                if (value == null) return;
                try
                {
                    if (value.Repeats != null)
                        for (int i = 0; i < value.Repeats.Length && i < LoopEngine.MaxSections; i++)
                            _engine.SetRepeats(i, value.Repeats[i]);
                    if (value.Labels != null)
                        for (int i = 0; i < value.Labels.Length && i < LoopEngine.MaxSections; i++)
                            _labels[i] = value.Labels[i] ?? "";
                    _refMachine = value.ReferenceMachine ?? "";
                    _engine.SetLayout(value.SongStart, value.SectionLen, value.SectionCount);
                    _layoutKnown = true;
                    // A song saved mid-play holds one section's markers: put the range back.
                    // Only if the machine is enabled: the engine drops it otherwise, so a
                    // disabled machine leaves the loop saved in the song alone.
                    _engine.RequestRestore();
                    Interlocked.Increment(ref _layoutVersion);
                }
                catch { }
            }
        }

        // ── Right-click menu ──────────────────────────────────────────────────

        public IEnumerable<IMenuItem> Commands
        {
            get
            {
                yield return new MenuItemVM()
                {
                    Text = "About...",
                    Command = new SimpleCommand()
                    {
                        CanExecuteDelegate = p => true,
                        ExecuteDelegate = p => MessageBox.Show(
                            $"Pedal Master Loop   v{Version}\n\n" +
                            "Loops each section of the song a set number of times,\n" +
                            "then plays on into the next, by moving the song loop.\n\n" +
                            "thepedal\n" +
                            "github.com/thepedal/pedal-loop-control\n" +
                            "GNU General Public License v3.0",
                            "About Pedal Master Loop")
                    }
                };
            }
        }
    }
}
