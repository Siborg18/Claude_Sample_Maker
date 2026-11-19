// Sample Maker - records whatever your PC is playing (WASAPI loopback) and saves it as .wav
// Build on Windows with Build.bat (uses the C# compiler that ships with Windows / .NET Framework 4).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace SampleMaker
{
    // ---------------- WASAPI COM interop ----------------
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        void GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        void Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        void Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        void GetBufferSize(out uint frames);
        void GetStreamLatency(out long latency);
        void GetCurrentPadding(out uint padding);
        void IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        void GetMixFormat(out IntPtr format);
        void GetDevicePeriod(out long defaultPeriod, out long minPeriod);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr handle);
        void GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        void GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        void ReleaseBuffer(uint frames);
        void GetNextPacketSize(out uint frames);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioRenderClient
    {
        void GetBuffer(uint frames, out IntPtr data);
        void ReleaseBuffer(uint frames, uint flags);
    }

    // ---------------- Loopback recorder ----------------
    class LoopbackRecorder
    {
        static Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        static Guid IID_IAudioCaptureClient = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
        static Guid IID_IAudioRenderClient = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
        static Guid SUBTYPE_FLOAT = new Guid("00000003-0000-0010-8000-00aa00389b71");
        static Guid SUBTYPE_PCM = new Guid("00000001-0000-0010-8000-00aa00389b71");

        const int CLSCTX_ALL = 0x17;
        const int AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        const uint BUFFERFLAGS_SILENT = 0x2;

        public int SampleRate;
        public int Channels;
        public volatile float Peak;
        readonly List<float> blocks = new List<float>(); // abs peak per ~10 ms, for the live waveform
        float blockMax; int blockCount;

        public float[] GetBlocks() { lock (sync) return blocks.ToArray(); }
        public string Error;
        public event EventHandler Failed;

        readonly List<float[]> chunks = new List<float[]>();
        readonly object sync = new object();
        Thread thread;
        volatile bool running;
        readonly ManualResetEvent started = new ManualResetEvent(false);

        public void Start()
        {
            lock (sync) { chunks.Clear(); blocks.Clear(); }
            blockMax = 0; blockCount = 0;
            Error = null;
            running = true;
            started.Reset();
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
            started.WaitOne(3000);
            if (Error != null) throw new Exception(Error);
        }

        public float[] Stop()
        {
            running = false;
            if (thread != null) thread.Join(3000);
            thread = null;
            lock (sync)
            {
                long total = 0;
                foreach (float[] c in chunks) total += c.Length;
                float[] all = new float[total];
                long pos = 0;
                foreach (float[] c in chunks) { Array.Copy(c, 0, all, pos, c.Length); pos += c.Length; }
                chunks.Clear();
                return all;
            }
        }

        void Run()
        {
            IAudioClient capClient = null, silClient = null;
            try
            {
                IMMDeviceEnumerator en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                IMMDevice dev;
                en.GetDefaultAudioEndpoint(0 /*eRender*/, 1 /*eMultimedia*/, out dev);

                object o;
                dev.Activate(ref IID_IAudioClient, CLSCTX_ALL, IntPtr.Zero, out o);
                capClient = (IAudioClient)o;

                IntPtr fmt;
                capClient.GetMixFormat(out fmt);
                int tag = Marshal.ReadInt16(fmt, 0) & 0xFFFF;
                Channels = Marshal.ReadInt16(fmt, 2);
                SampleRate = Marshal.ReadInt32(fmt, 4);
                int bits = Marshal.ReadInt16(fmt, 14);
                bool isFloat = tag == 3;
                if (tag == 0xFFFE)
                {
                    byte[] g = new byte[16];
                    Marshal.Copy(new IntPtr(fmt.ToInt64() + 24), g, 0, 16);
                    Guid sub = new Guid(g);
                    if (sub == SUBTYPE_FLOAT) isFloat = true;
                    else if (sub != SUBTYPE_PCM) throw new Exception("Unsupported audio format on your output device.");
                }
                if (isFloat && bits != 32) throw new Exception("Unsupported float format (" + bits + " bit).");
                if (!isFloat && bits != 16 && bits != 24 && bits != 32) throw new Exception("Unsupported PCM format (" + bits + " bit).");
                int bytesPerFrame = Channels * bits / 8;

                capClient.Initialize(0, AUDCLNT_STREAMFLAGS_LOOPBACK, 2000000, 0, fmt, IntPtr.Zero);
                capClient.GetService(ref IID_IAudioCaptureClient, out o);
                IAudioCaptureClient cap = (IAudioCaptureClient)o;

                // Play silence on the same device so the loopback stream keeps delivering data
                // even when nothing else is playing (keeps gaps/timing intact).
                IAudioRenderClient ren = null;
                uint silSize = 0;
                try
                {
                    dev.Activate(ref IID_IAudioClient, CLSCTX_ALL, IntPtr.Zero, out o);
                    silClient = (IAudioClient)o;
                    silClient.Initialize(0, 0, 2000000, 0, fmt, IntPtr.Zero);
                    silClient.GetBufferSize(out silSize);
                    silClient.GetService(ref IID_IAudioRenderClient, out o);
                    ren = (IAudioRenderClient)o;
                    IntPtr p;
                    ren.GetBuffer(silSize, out p);
                    ren.ReleaseBuffer(silSize, BUFFERFLAGS_SILENT);
                    silClient.Start();
                }
                catch { ren = null; silClient = null; }

                Marshal.FreeCoTaskMem(fmt);
                capClient.Start();
                started.Set();

                byte[] raw = new byte[0];
                while (running)
                {
                    Thread.Sleep(5);

                    if (ren != null)
                    {
                        try
                        {
                            uint pad;
                            silClient.GetCurrentPadding(out pad);
                            uint free = silSize - pad;
                            if (free > 0)
                            {
                                IntPtr p;
                                ren.GetBuffer(free, out p);
                                ren.ReleaseBuffer(free, BUFFERFLAGS_SILENT);
                            }
                        }
                        catch { }
                    }

                    uint next;
                    cap.GetNextPacketSize(out next);
                    while (next > 0)
                    {
                        IntPtr data; uint frames, flags; ulong dp, qp;
                        cap.GetBuffer(out data, out frames, out flags, out dp, out qp);
                        int n = (int)frames * Channels;
                        float[] buf = new float[n];
                        float peak = 0;
                        if ((flags & BUFFERFLAGS_SILENT) == 0 && frames > 0)
                        {
                            int nb = (int)frames * bytesPerFrame;
                            if (raw.Length < nb) raw = new byte[nb];
                            Marshal.Copy(data, raw, 0, nb);
                            for (int i = 0; i < n; i++)
                            {
                                float v;
                                if (isFloat) v = BitConverter.ToSingle(raw, i * 4);
                                else if (bits == 16) v = BitConverter.ToInt16(raw, i * 2) / 32768f;
                                else if (bits == 24) v = ((raw[i * 3] << 8 | raw[i * 3 + 1] << 16 | raw[i * 3 + 2] << 24) >> 8) / 8388608f;
                                else v = BitConverter.ToInt32(raw, i * 4) / 2147483648f;
                                buf[i] = v;
                                float a = Math.Abs(v);
                                if (a > peak) peak = a;
                            }
                        }
                        cap.ReleaseBuffer(frames);
                        if (peak > Peak) Peak = peak;
                        int blockFrames = Math.Max(1, SampleRate / 100);
                        lock (sync)
                        {
                            chunks.Add(buf);
                            for (int f = 0; f < (int)frames; f++)
                            {
                                for (int c = 0; c < Channels; c++)
                                {
                                    float a = Math.Abs(buf[f * Channels + c]);
                                    if (a > blockMax) blockMax = a;
                                }
                                if (++blockCount >= blockFrames) { blocks.Add(blockMax); blockMax = 0; blockCount = 0; }
                            }
                        }
                        cap.GetNextPacketSize(out next);
                    }
                }
            }
            catch (Exception ex)
            {
                Error = ex.Message;
                bool wasStarted = started.WaitOne(0);
                started.Set();
                running = false;
                if (wasStarted && Failed != null) Failed(this, EventArgs.Empty);
            }
            finally
            {
                try { if (capClient != null) capClient.Stop(); } catch { }
                try { if (silClient != null) silClient.Stop(); } catch { }
            }
        }
    }

    // ---------------- WAV writing ----------------
    static class Wav
    {
        // bitDepth: 16, 24, or 32 (32 = float)
        public static byte[] Build(float[] s, int channels, int rate, int bitDepth)
        {
            int bps = bitDepth / 8;
            int dataLen = s.Length * bps;
            MemoryStream ms = new MemoryStream(44 + dataLen);
            BinaryWriter w = new BinaryWriter(ms);
            w.Write(new char[] { 'R', 'I', 'F', 'F' });
            w.Write(36 + dataLen);
            w.Write(new char[] { 'W', 'A', 'V', 'E', 'f', 'm', 't', ' ' });
            w.Write(16);
            w.Write((short)(bitDepth == 32 ? 3 : 1));
            w.Write((short)channels);
            w.Write(rate);
            w.Write(rate * channels * bps);
            w.Write((short)(channels * bps));
            w.Write((short)bitDepth);
            w.Write(new char[] { 'd', 'a', 't', 'a' });
            w.Write(dataLen);
            foreach (float f in s)
            {
                float v = f > 1f ? 1f : (f < -1f ? -1f : f);
                if (bitDepth == 32) w.Write(v);
                else if (bitDepth == 16) w.Write((short)Math.Round(v * 32767f));
                else
                {
                    int i = (int)Math.Round(v * 8388607.0);
                    w.Write((byte)i); w.Write((byte)(i >> 8)); w.Write((byte)(i >> 16));
                }
            }
            w.Flush();
            return ms.ToArray();
        }
    }

    // ---------------- UI ----------------
    class MainForm : Form
    {
        LoopbackRecorder rec = new LoopbackRecorder();
        bool recording;
        DateTime recStart;
        float[] sample;          // interleaved, stereo (or mono)
        int sampleCh, sampleRate;
        float meter;
        System.Media.SoundPlayer player;

        Button btnRec, btnPlay, btnSave, btnTrimSel, btnClear, btnUndo;
        readonly List<float[]> undoStack = new List<float[]>(); // previous versions of 'sample'
        float[] view;             // what's shown / previewed / saved (sample after silence trim)
        int selA = -1, selB = -1; // selection in frames of 'view' (selA < selB)
        bool dragging;
        int dragStartX;
        long previewOffset;       // first frame of what's being previewed
        Label lblTime, lblStatus;
        Panel meterPanel, wavePanel;
        Peaks staticPeaks;        // per-pixel peaks of the finished sample
        DateTime previewStart;
        double previewDur;
        CheckBox chkTrim;
        ComboBox cboBits;
        System.Windows.Forms.Timer uiTimer;

        static readonly Color Bg = Color.FromArgb(30, 30, 34);
        static readonly Color Fg = Color.FromArgb(230, 230, 230);
        static readonly Color Dim = Color.FromArgb(150, 150, 158);
        static readonly Color Red = Color.FromArgb(214, 48, 49);

        float scale = 1f;
        int D(int v) { return (int)Math.Round(v * scale); }
        void Place(Control c, int x, int y, int w, int h) { c.SetBounds(D(x), D(y), D(w), D(h)); }

        public MainForm()
        {
            using (Graphics g = CreateGraphics()) scale = g.DpiX / 96f;
            Text = "Sample Maker";
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Bg;
            ForeColor = Fg;
            Font = new Font("Segoe UI", 9.5f);
            ClientSize = new Size(D(640), D(458));

            btnRec = MakeButton("● Record", 20, 20, 130, 50, Red);
            btnRec.Font = new Font("Segoe UI", 12f, FontStyle.Bold);
            btnRec.Click += delegate { ToggleRecord(); };

            lblTime = new Label();
            lblTime.Text = "00:00.0";
            lblTime.Font = new Font("Consolas", 24f);
            Place(lblTime, 170, 22, 300, 45);
            Controls.Add(lblTime);

            wavePanel = new Panel();
            Place(wavePanel, 20, 82, 600, 170);
            wavePanel.BackColor = Color.FromArgb(22, 22, 26);
            wavePanel.Paint += PaintWave;
            typeof(Panel).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).SetValue(wavePanel, true, null);
            wavePanel.Cursor = Cursors.IBeam;
            wavePanel.MouseDown += WaveMouseDown;
            wavePanel.MouseMove += WaveMouseMove;
            wavePanel.MouseUp += WaveMouseUp;
            Controls.Add(wavePanel);

            meterPanel = new Panel();
            Place(meterPanel, 20, 258, 600, 8);
            meterPanel.BackColor = Color.FromArgb(50, 50, 56);
            meterPanel.Paint += PaintMeter;
            typeof(Panel).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).SetValue(meterPanel, true, null);
            Controls.Add(meterPanel);

            chkTrim = new CheckBox();
            chkTrim.Text = "Trim silence at start/end";
            chkTrim.Checked = true;
            Place(chkTrim, 20, 276, 260, 24);
            chkTrim.CheckedChanged += delegate { if (sample != null && !recording) { StopPreview(); UpdateStatusForSample(); } };
            Controls.Add(chkTrim);

            Label lb = new Label();
            lb.Text = "Format:";
            Place(lb, 428, 279, 57, 22);
            Controls.Add(lb);
            cboBits = new ComboBox();
            cboBits.DropDownStyle = ComboBoxStyle.DropDownList;
            cboBits.Items.AddRange(new object[] { "16-bit", "24-bit", "32-bit float" });
            cboBits.SelectedIndex = 1;
            Place(cboBits, 485, 276, 135, 24);
            Controls.Add(cboBits);

            btnPlay = MakeButton("▶ Preview", 20, 312, 130, 40, Color.FromArgb(60, 60, 68));
            btnPlay.Click += delegate { TogglePreview(); };
            btnTrimSel = MakeButton("✂ Trim to selection", 158, 312, 170, 40, Color.FromArgb(60, 60, 68));
            btnTrimSel.Click += delegate { TrimToSelection(); };
            btnUndo = MakeButton("↶ Undo", 336, 312, 140, 40, Color.FromArgb(60, 60, 68));
            btnUndo.Click += delegate { Undo(); };
            btnUndo.Enabled = false;
            btnClear = MakeButton("Clear", 484, 312, 136, 40, Color.FromArgb(60, 60, 68));
            btnClear.Click += delegate { ClearSample(); };
            btnSave = MakeButton("Save as .wav…", 20, 360, 600, 40, Color.FromArgb(40, 120, 200));
            btnSave.Click += delegate { SaveWav(); };
            btnPlay.Enabled = btnSave.Enabled = btnTrimSel.Enabled = btnClear.Enabled = false;

            lblStatus = new Label();
            lblStatus.ForeColor = Dim;
            Place(lblStatus, 20, 410, 600, 44);
            lblStatus.Text = "Press Record, play something on your PC, then press Stop.";
            Controls.Add(lblStatus);

            uiTimer = new System.Windows.Forms.Timer();
            uiTimer.Interval = 40;
            uiTimer.Tick += delegate { Tick(); };
            uiTimer.Start();

            rec.Failed += delegate { BeginInvoke(new MethodInvoker(delegate { OnRecordFailed(); })); };
            KeyPreview = true;
            KeyDown += delegate(object o, KeyEventArgs e)
            {
                if (e.Control && e.KeyCode == Keys.Z) { Undo(); e.Handled = true; e.SuppressKeyPress = true; }
            };
            FormClosing += delegate { if (recording) rec.Stop(); StopPreview(); };
        }

        Button MakeButton(string text, int x, int y, int w, int h, Color back)
        {
            Button b = new Button();
            b.Text = text;
            Place(b, x, y, w, h);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.BackColor = back;
            b.ForeColor = Color.White;
            b.Cursor = Cursors.Hand;
            Controls.Add(b);
            return b;
        }

        void ToggleRecord()
        {
            if (!recording)
            {
                StopPreview();
                try { rec.Start(); }
                catch (Exception ex) { MessageBox.Show(this, "Could not start recording:\n" + ex.Message, "Sample Maker"); return; }
                recording = true;
                PushUndo();
                btnUndo.Enabled = false;
                staticPeaks = null;
                view = null; selA = selB = -1;
                recStart = DateTime.Now;
                btnRec.Text = "■ Stop";
                btnRec.BackColor = Color.FromArgb(90, 90, 98);
                btnPlay.Enabled = btnSave.Enabled = btnTrimSel.Enabled = btnClear.Enabled = cboBits.Enabled = chkTrim.Enabled = false;
                lblStatus.Text = "Recording your PC's audio (" + rec.SampleRate + " Hz)…";
            }
            else
            {
                recording = false;
                float[] all = rec.Stop();
                btnRec.Text = "● Record";
                btnRec.BackColor = Red;
                cboBits.Enabled = chkTrim.Enabled = true;
                ProcessRecording(all, rec.Channels, rec.SampleRate);
                btnUndo.Enabled = undoStack.Count > 0;
            }
        }

        void OnRecordFailed()
        {
            if (!recording) return;
            recording = false;
            float[] all = rec.Stop();
            btnRec.Text = "● Record";
            btnRec.BackColor = Red;
            cboBits.Enabled = chkTrim.Enabled = true;
            ProcessRecording(all, rec.Channels, rec.SampleRate);
            btnUndo.Enabled = undoStack.Count > 0;
            MessageBox.Show(this, "Recording stopped: " + rec.Error + "\n(Did your audio device change?)", "Sample Maker");
        }

        void ProcessRecording(float[] all, int ch, int rate)
        {
            // Keep stereo: surround setups get their front left/right channels.
            int outCh = ch >= 2 ? 2 : 1;
            int frames = ch > 0 ? all.Length / ch : 0;
            float[] s = new float[frames * outCh];
            for (int f = 0; f < frames; f++)
                for (int c = 0; c < outCh; c++)
                    s[f * outCh + c] = all[f * ch + c];

            sample = s; sampleCh = outCh; sampleRate = rate;
            UpdateStatusForSample();
        }

        float[] GetOutputSamples()
        {
            if (sample == null) return null;
            if (!chkTrim.Checked) return sample;
            const float thr = 0.001f; // about -60 dB
            int frames = sample.Length / sampleCh;
            int first = -1, last = -1;
            for (int f = 0; f < frames && first < 0; f++)
                for (int c = 0; c < sampleCh; c++)
                    if (Math.Abs(sample[f * sampleCh + c]) > thr) { first = f; break; }
            if (first < 0) return new float[0];
            for (int f = frames - 1; f >= 0 && last < 0; f--)
                for (int c = 0; c < sampleCh; c++)
                    if (Math.Abs(sample[f * sampleCh + c]) > thr) { last = f; break; }
            float[] r = new float[(last - first + 1) * sampleCh];
            Array.Copy(sample, first * sampleCh, r, 0, r.Length);
            return r;
        }

        void UpdateStatusForSample()
        {
            float[] o = GetOutputSamples();
            view = o;
            selA = selB = -1;
            double secs = o == null ? 0 : (double)o.Length / sampleCh / sampleRate;
            staticPeaks = BuildPixelPeaks(o, sampleCh, wavePanel.Width);
            wavePanel.Invalidate();
            btnClear.Enabled = sample != null;
            btnTrimSel.Enabled = false;
            if (o == null || o.Length == 0)
            {
                lblStatus.Text = "Nothing was heard — make sure sound is playing on your default output device.";
                btnPlay.Enabled = btnSave.Enabled = false;
            }
            else
            {
                btnPlay.Enabled = btnSave.Enabled = true;
            }
            UpdateSelectionStatus();
            lblTime.Text = FormatTime(secs);
        }

        int ViewFrames { get { return view == null ? 0 : view.Length / sampleCh; } }
        bool HasSelection { get { return selA >= 0 && selB > selA; } }

        void UpdateSelectionStatus()
        {
            if (view == null || view.Length == 0) return;
            if (HasSelection)
                lblStatus.Text = string.Format("Selection: {0:0.00} s (starts at {1:0.00} s). Preview plays it; Trim keeps only it. Click to deselect.",
                    (double)(selB - selA) / sampleRate, (double)selA / sampleRate);
            else
                lblStatus.Text = string.Format("{0:0.00} s, {1} Hz, {2}. Drag on the waveform to select a section.",
                    (double)ViewFrames / sampleRate, sampleRate, sampleCh == 2 ? "stereo" : "mono");
            btnTrimSel.Enabled = HasSelection;
        }

        int XToFrame(int x)
        {
            int w = wavePanel.Width;
            x = Math.Max(0, Math.Min(w, x));
            return (int)((long)ViewFrames * x / w);
        }

        void WaveMouseDown(object sender, MouseEventArgs e)
        {
            if (recording || e.Button != MouseButtons.Left || ViewFrames == 0) return;
            StopPreview();
            dragging = true;
            dragStartX = e.X;
            selA = selB = -1;
            wavePanel.Invalidate();
        }

        void WaveMouseMove(object sender, MouseEventArgs e)
        {
            if (!dragging) return;
            if (Math.Abs(e.X - dragStartX) >= 3)
            {
                selA = XToFrame(Math.Min(dragStartX, e.X));
                selB = XToFrame(Math.Max(dragStartX, e.X));
            }
            else selA = selB = -1;
            wavePanel.Invalidate();
            UpdateSelectionStatus();
        }

        void WaveMouseUp(object sender, MouseEventArgs e)
        {
            if (!dragging) return;
            WaveMouseMove(sender, e);
            dragging = false;
        }

        void TrimToSelection()
        {
            if (!HasSelection || view == null) return;
            StopPreview();
            float[] r = new float[(selB - selA) * sampleCh];
            Array.Copy(view, (long)selA * sampleCh, r, 0, r.Length);
            PushUndo();
            sample = r;
            UpdateStatusForSample();
        }

        void PushUndo()
        {
            if (sample == null) return;
            undoStack.Add(sample);
            if (undoStack.Count > 30) undoStack.RemoveAt(0);
            btnUndo.Enabled = true;
        }

        void Undo()
        {
            if (recording || undoStack.Count == 0) return;
            StopPreview();
            sample = undoStack[undoStack.Count - 1];
            undoStack.RemoveAt(undoStack.Count - 1);
            btnUndo.Enabled = undoStack.Count > 0;
            UpdateStatusForSample();
            if (view != null && view.Length > 0) lblStatus.Text = "Undone. " + lblStatus.Text;
        }

        void ClearSample()
        {
            StopPreview();
            PushUndo();
            sample = null; view = null; staticPeaks = null;
            selA = selB = -1;
            btnPlay.Enabled = btnSave.Enabled = btnTrimSel.Enabled = btnClear.Enabled = false;
            lblTime.Text = FormatTime(0);
            lblStatus.Text = "Cleared. Press Record to capture a new sample (or Undo to bring it back).";
            wavePanel.Invalidate();
        }

        void TogglePreview()
        {
            if (player != null) { StopPreview(); return; }
            if (view == null || view.Length == 0) return;
            float[] o = view;
            previewOffset = 0;
            if (HasSelection)
            {
                o = new float[(selB - selA) * sampleCh];
                Array.Copy(view, (long)selA * sampleCh, o, 0, o.Length);
                previewOffset = selA;
            }
            player = new System.Media.SoundPlayer(new MemoryStream(Wav.Build(o, sampleCh, sampleRate, 16)));
            player.Play();
            previewStart = DateTime.Now;
            previewDur = (double)o.Length / sampleCh / sampleRate;
            btnPlay.Text = "■ Stop preview";
        }

        void StopPreview()
        {
            if (player == null) return;
            player.Stop();
            player.Dispose();
            player = null;
            btnPlay.Text = "▶ Preview";
            wavePanel.Invalidate();
        }

        void SaveWav()
        {
            float[] o = view;
            if (o == null || o.Length == 0) return;
            int bits = cboBits.SelectedIndex == 0 ? 16 : (cboBits.SelectedIndex == 1 ? 24 : 32);

            string dir = LoadLastFolder();
            if (dir == null)
            {
                // First save: a "Sample Maker" folder in the user's Music folder (after that, the last folder used).
                dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "Sample Maker");
                try { Directory.CreateDirectory(dir); }
                catch
                {
                    // Music folder not available - fall back to a Samples folder next to the app
                    dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Samples");
                    try { Directory.CreateDirectory(dir); } catch { }
                }
            }

            SaveFileDialog d = new SaveFileDialog();
            d.Filter = "WAV audio (*.wav)|*.wav";
            d.DefaultExt = "wav";
            d.InitialDirectory = dir;
            d.FileName = "Sample_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".wav";
            if (d.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                File.WriteAllBytes(d.FileName, Wav.Build(o, sampleCh, sampleRate, bits));
                lblStatus.Text = "Saved " + Path.GetFileName(d.FileName);
                SaveLastFolder(Path.GetDirectoryName(d.FileName));
            }
            catch (Exception ex) { MessageBox.Show(this, "Could not save:\n" + ex.Message, "Sample Maker"); }
        }

        static string SettingsFile
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SampleMaker", "lastfolder.txt"); }
        }

        static string LoadLastFolder()
        {
            try
            {
                string d = File.ReadAllText(SettingsFile).Trim();
                // Ignore the old default (Samples next to the app) so the new default takes over
                string oldDefault = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Samples");
                if (string.Equals(Path.GetFullPath(d).TrimEnd('\\'), Path.GetFullPath(oldDefault).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return null;
                return Directory.Exists(d) ? d : null;
            }
            catch { return null; }
        }

        static void SaveLastFolder(string dir)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile));
                File.WriteAllText(SettingsFile, dir);
            }
            catch { }
        }

        void Tick()
        {
            float p = rec.Peak; rec.Peak = 0;
            meter = recording ? Math.Max(p, meter * 0.85f) : meter * 0.8f;
            meterPanel.Invalidate();
            if (recording) wavePanel.Invalidate();
            if (player != null)
            {
                if ((DateTime.Now - previewStart).TotalSeconds >= previewDur + 0.1) StopPreview();
                else wavePanel.Invalidate();
            }
            if (recording) lblTime.Text = FormatTime((DateTime.Now - recStart).TotalSeconds);
        }

        void PaintMeter(object sender, PaintEventArgs e)
        {
            int w = meterPanel.Width;
            float db = meter > 0.00001f ? 20f * (float)Math.Log10(meter) : -100f;
            float frac = Math.Max(0f, Math.Min(1f, (db + 60f) / 60f));
            Color c = db > -1f ? Red : (db > -9f ? Color.FromArgb(230, 180, 40) : Color.FromArgb(60, 190, 110));
            using (SolidBrush b = new SolidBrush(c))
                e.Graphics.FillRectangle(b, 0, 0, (int)(w * frac), meterPanel.Height);
        }

        // Per-pixel min / max / RMS of the finished sample (all channels combined)
        class Peaks { public float[] Min, Max, Rms; public float Top; }

        static Peaks BuildPixelPeaks(float[] s, int ch, int w)
        {
            if (s == null || s.Length == 0) return null;
            int frames = s.Length / ch;
            Peaks p = new Peaks();
            p.Min = new float[w]; p.Max = new float[w]; p.Rms = new float[w];
            for (int x = 0; x < w; x++)
            {
                long a = (long)frames * x / w, b = Math.Max(a + 1, (long)frames * (x + 1) / w);
                float mn = 0, mx = 0; double sq = 0; long cnt = 0;
                for (long f = a; f < b && f < frames; f++)
                    for (int c = 0; c < ch; c++)
                    {
                        float v = s[f * ch + c];
                        if (v < mn) mn = v;
                        if (v > mx) mx = v;
                        sq += v * v; cnt++;
                    }
                p.Min[x] = mn; p.Max[x] = mx;
                p.Rms[x] = cnt > 0 ? (float)Math.Sqrt(sq / cnt) : 0f;
                p.Top = Math.Max(p.Top, Math.Max(mx, -mn));
            }
            return p;
        }

        // Display zoom so the loudest peak nearly fills the view (doesn't change the audio)
        static float DisplayGain(float top)
        {
            if (top <= 0.0001f) return 1f;
            return Math.Min(0.95f / top, 40f);
        }

        void PaintWave(object sender, PaintEventArgs e)
        {
            int w = wavePanel.Width, h = wavePanel.Height;
            float mid = h / 2f, half = h / 2f - 2f;
            Graphics g = e.Graphics;

            using (Pen grid = new Pen(Color.FromArgb(40, 40, 46)))
            {
                g.DrawLine(grid, 0, h / 4, w, h / 4);
                g.DrawLine(grid, 0, h * 3 / 4, w, h * 3 / 4);
            }
            using (Pen centre = new Pen(Color.FromArgb(60, 60, 68)))
                g.DrawLine(centre, 0, (int)mid, w, (int)mid);

            int vf = ViewFrames;
            if (!recording && HasSelection && vf > 0)
            {
                int x1 = (int)((long)selA * w / vf), x2 = (int)((long)selB * w / vf);
                using (SolidBrush sb = new SolidBrush(Color.FromArgb(70, 90, 170, 240)))
                    g.FillRectangle(sb, x1, 0, Math.Max(1, x2 - x1), h);
                using (Pen ep = new Pen(Color.FromArgb(160, 90, 170, 240)))
                {
                    g.DrawLine(ep, x1, 0, x1, h);
                    g.DrawLine(ep, x2, 0, x2, h);
                }
            }

            if (recording)
            {
                // Live: the whole recording so far, squeezed to fit (1 block per pixel while it's short)
                float[] bl = rec.GetBlocks();
                int n = bl.Length;
                if (n == 0) return;
                int cols = Math.Min(w, n);
                float[] px = new float[cols];
                float top = 0;
                for (int x = 0; x < cols; x++)
                {
                    int a = (int)((long)n * x / cols), b = Math.Max(a + 1, (int)((long)n * (x + 1) / cols));
                    float m = 0;
                    for (int i = a; i < b && i < n; i++) if (bl[i] > m) m = bl[i];
                    px[x] = m;
                    if (m > top) top = m;
                }
                float gain = DisplayGain(top);
                using (Pen pen = new Pen(Color.FromArgb(235, 90, 90)))
                    for (int x = 0; x < cols; x++)
                    {
                        float y = Math.Min(half, px[x] * gain * half);
                        g.DrawLine(pen, x, mid - y, x, mid + y + 1);
                    }
                return;
            }

            Peaks p = staticPeaks;
            if (p == null) return;
            float gn = DisplayGain(p.Top);
            using (Pen outer = new Pen(Color.FromArgb(70, 135, 200)))
            using (Pen inner = new Pen(Color.FromArgb(150, 210, 255)))
            {
                for (int x = 0; x < p.Max.Length; x++)
                {
                    float yTop = mid - Math.Min(half, p.Max[x] * gn * half);
                    float yBot = mid - Math.Max(-half, p.Min[x] * gn * half);
                    g.DrawLine(outer, x, yTop, x, yBot + 1);
                    float r = Math.Min(half, p.Rms[x] * gn * half);
                    g.DrawLine(inner, x, mid - r, x, mid + r + 1);
                }
            }

            if (player != null && previewDur > 0 && vf > 0)
            {
                double t = Math.Min(previewDur, (DateTime.Now - previewStart).TotalSeconds);
                int x = (int)(w * (previewOffset + t * sampleRate) / vf);
                using (Pen ph = new Pen(Color.White))
                    g.DrawLine(ph, x, 0, x, h);
            }
        }

        static string FormatTime(double secs)
        {
            int m = (int)(secs / 60);
            return string.Format("{0:00}:{1:00.0}", m, secs - m * 60);
        }

        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main()
        {
            try { SetProcessDPIAware(); } catch { } // sharp text/waveform on scaled displays
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }
}
