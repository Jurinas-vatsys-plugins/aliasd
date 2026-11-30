using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using vatsys;

namespace AliasPlugin
{
    /// <summary>
    /// Inserts a "callsign box" to the left of vatSys message text boxes:
    ///  - automatically filled with the aircraft currently selected in vatSys;
    ///  - with nothing selected, type a callsign in the message box and press Tab to put it there (a later selection overrides it);
    ///  - the callsign is prefixed to every message sent.
    /// </summary>
    internal class CallsignBoxManager
    {
        /// <summary>Control names of vatSys message text boxes: ChatWindow.messageBox and the VSCS textMessageBox.</summary>
        private static readonly HashSet<string> MessageBoxNames = new HashSet<string> { "messageBox", "textMessageBox" };

        private readonly Func<Config> cfg;
        private readonly Dictionary<TextBoxBase, Binding> bindings = new Dictionary<TextBoxBase, Binding>();
        private readonly HashSet<TextBoxBase> callsignBoxes = new HashSet<TextBoxBase>();
        private readonly Timer scanTimer;
        private string lastSelected;

        public CallsignBoxManager(Func<Config> cfg)
        {
            this.cfg = cfg;
            scanTimer = new Timer { Interval = 500 };
            scanTimer.Tick += (s, e) => Scan();
            scanTimer.Start();
            MMI.SelectedTrackChanged += OnSelectedTrackChanged;
        }

        public bool IsCallsignBox(TextBoxBase tb) => callsignBoxes.Contains(tb);

        public bool IsManaged(TextBoxBase tb) => bindings.ContainsKey(tb);

        /// <summary>The callsign in the callsign box attached to this message box (null if empty).</summary>
        public string GetCallsign(TextBoxBase msg)
        {
            if (bindings.TryGetValue(msg, out var b))
            {
                var cs = b.Box.Text.Trim();
                return cs.Length == 0 ? null : cs;
            }
            return null;
        }

        public void SetCallsign(TextBoxBase msg, string callsign)
        {
            if (bindings.TryGetValue(msg, out var b))
                b.Box.Text = (callsign ?? "").Trim().ToUpperInvariant();
        }

        // ------------------------------------------------------------ selected aircraft

        private void OnSelectedTrackChanged(object sender, EventArgs e)
        {
            // The event may be raised off the UI thread.
            var any = bindings.Values.FirstOrDefault()?.Box;
            if (any != null && any.InvokeRequired)
            {
                try { any.BeginInvoke((MethodInvoker)ApplySelection); } catch { }
                return;
            }
            ApplySelection();
        }

        private static string SelectedCallsign()
        {
            try
            {
                var t = MMI.SelectedTrack;
                if (t == null) return null;
                var cs = t.GetFDR()?.Callsign;
                if (string.IsNullOrWhiteSpace(cs)) cs = t.GetPilot()?.Callsign;
                return string.IsNullOrWhiteSpace(cs) ? null : cs.Trim().ToUpperInvariant();
            }
            catch { return null; }
        }

        private void ApplySelection()
        {
            string cs = SelectedCallsign();
            if (cs == lastSelected) return;
            foreach (var b in bindings.Values)
            {
                if (cs != null)
                    b.Box.Text = cs; // a selected aircraft overrides manual input
                else
                    b.Box.Text = ""; // nothing selected on the radar: leave the box empty
            }
            lastSelected = cs;
        }

        /// <summary>
        /// Esc: empties every callsign box and deselects the aircraft on the radar.
        /// Returns false if there was nothing to clear.
        /// </summary>
        public bool ClearAndDeselect()
        {
            bool changed = false;
            try
            {
                if (MMI.SelectedTrack != null) { MMI.SelectedTrack = null; changed = true; }
            }
            catch (Exception ex) { Log("Deselect track failed: " + ex.Message); }
            try
            {
                if (MMI.SelectedGroundTrack != null) { MMI.SelectedGroundTrack = null; changed = true; }
            }
            catch (Exception ex) { Log("Deselect ground track failed: " + ex.Message); }

            foreach (var b in bindings.Values)
                if (b.Box.TextLength > 0) { b.Box.Text = ""; changed = true; }
            lastSelected = null;
            return changed;
        }

        // ------------------------------------------------------------ finding message boxes

        public Action<string> Log = _ => { };
        private bool loggedScan;

        private void Scan()
        {
            var c = cfg();
            if (c == null || !c.CallsignBox) return;
            try
            {
                var forms = AllForms();
                if (!loggedScan)
                {
                    loggedScan = true;
                    Log("Callsign box: scanned windows: " + string.Join(", ", forms.Select(f => f.GetType().Name).Distinct()));
                }
                foreach (Form f in forms)
                {
                    if (f.IsDisposed) continue;
                    foreach (var tb in FindMessageBoxes(f).ToArray())
                    {
                        if (bindings.ContainsKey(tb)) continue;
                        // Match on the vatSys window that owns the box, not the top-level window:
                        // window-manager plugins may host vatSys windows inside their own forms.
                        var owner = OwningWindow(tb, c.CallsignBoxWindows);
                        if (owner == null) continue;
                        Attach(tb);
                        Log($"Callsign box attached to {owner.GetType().Name}.{tb.Name} (window \"{owner.Text}\")");
                    }
                }
                // Fallback in case the selection event did not fire.
                ApplySelection();
            }
            catch (Exception ex)
            {
                Log("Callsign box error: " + ex);
            }
        }

        // Application.OpenForms loses forms whose handle was recreated, so enumerate this thread's top-level windows directly.
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool EnumThreadWindows(uint threadId, EnumWindowsProc cb, IntPtr lParam);

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        private static List<Form> AllForms()
        {
            var list = new List<Form>();
            foreach (Form f in Application.OpenForms)
                if (!list.Contains(f)) list.Add(f);
            EnumThreadWindows(GetCurrentThreadId(), (h, l) =>
            {
                if (Control.FromHandle(h) is Form f && !list.Contains(f)) list.Add(f);
                return true;
            }, IntPtr.Zero);
            foreach (var f in VatSysWindows())
                if (!list.Contains(f)) list.Add(f);
            return list;
        }

        /// <summary>
        /// The windows vatSys itself keeps track of (VSCSWindow, ATC / system message windows, private chat windows),
        /// so chat windows are found even when they are not ordinary top-level windows.
        /// </summary>
        private static IEnumerable<Form> VatSysWindows()
        {
            var result = new List<Form>();
            try
            {
                foreach (var fi in typeof(MMI).GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    var ft = fi.FieldType;
                    bool isForm = typeof(Form).IsAssignableFrom(ft);
                    bool isFormList = ft.IsGenericType && ft.GetGenericArguments().Length == 1
                                      && typeof(Form).IsAssignableFrom(ft.GetGenericArguments()[0])
                                      && typeof(System.Collections.IEnumerable).IsAssignableFrom(ft);
                    if (!isForm && !isFormList) continue;
                    object v;
                    try { v = fi.GetValue(null); } catch { continue; }
                    if (v is Form f) result.Add(f);
                    else if (v is System.Collections.IEnumerable e)
                        foreach (var o in e.Cast<object>().ToArray())
                            if (o is Form lf) result.Add(lf);
                }
            }
            catch { }
            return result;
        }

        /// <summary>The nearest enclosing window whose type is one of <paramref name="types"/>, or null.</summary>
        private static Control OwningWindow(Control c, HashSet<string> types)
        {
            for (var p = c.Parent; p != null; p = p.Parent)
                if (p is Form && types.Contains(p.GetType().Name))
                    return p;
            return null;
        }

        private static IEnumerable<TextBoxBase> FindMessageBoxes(Control root)
        {
            foreach (Control ch in root.Controls)
            {
                if (ch is TextBoxBase tb && MessageBoxNames.Contains(ch.Name) && !tb.ReadOnly)
                    yield return tb;
                foreach (var x in FindMessageBoxes(ch))
                    yield return x;
            }
        }

        private void Attach(TextBoxBase msg)
        {
            if (msg.Parent == null) return;
            var box = new TextField
            {
                Name = "aliasCallsignBox",
                CharacterCasing = CharacterCasing.Upper,
                Font = msg.Font,
                MaxLength = 10,
                TabStop = false,
                NumericCharOnly = false,
            };
            var b = new Binding(msg, box);
            bindings[msg] = b;
            callsignBoxes.Add(box);
            box.Text = SelectedCallsign() ?? "";

            msg.Parent.Controls.Add(box);
            box.BringToFront();
            b.Relayout();

            msg.LocationChanged += (s, e) => b.Relayout();
            msg.SizeChanged += (s, e) => b.Relayout();
            // Follow the message box being shown / hidden, but not its window being hidden
            // (the box then hides with the window anyway and must come back with it).
            msg.VisibleChanged += (s, e) => { if (msg.Parent == null || msg.Parent.Visible) box.Visible = msg.Visible; };
            msg.ParentChanged += (s, e) => { if (msg.Parent != null && box.Parent != msg.Parent) { msg.Parent.Controls.Add(box); b.Relayout(); } };
            msg.Disposed += (s, e) =>
            {
                bindings.Remove(msg);
                callsignBoxes.Remove(box);
                try { box.Dispose(); } catch { }
            };
            box.Visible = msg.Parent.Visible ? msg.Visible : true;

            HookSend(msg);
        }

        // ------------------------------------------------------------ callsign prefix

        /// <summary>
        /// Makes sure the callsign prefix is in the text before vatSys sends it: vatSys sends
        /// messageBox.Text from TextField.OnReturn (Enter) and from the Send button's Click,
        /// so our handler is put in front of vatSys' OnReturn handler and on the Send button's MouseDown.
        /// </summary>
        private void HookSend(TextBoxBase msg)
        {
            try
            {
                var fi = msg.GetType().GetField("OnReturn", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (fi != null && fi.FieldType == typeof(EventHandler))
                {
                    var existing = (EventHandler)fi.GetValue(msg);
                    fi.SetValue(msg, (EventHandler)Delegate.Combine((EventHandler)((s, e) => ApplyPrefix(msg)), existing));
                }
                else Log($"Callsign box: no OnReturn event on {msg.GetType().Name}, prefix only via Enter key");
            }
            catch (Exception ex) { Log("Callsign box: hooking OnReturn failed: " + ex.Message); }

            try
            {
                foreach (var btn in FindSendButtons(msg))
                {
                    btn.MouseDown += (s, e) => { if (e.Button == MouseButtons.Left) ApplyPrefix(msg); };
                    Log($"Callsign box: prefix also on {btn.Name}");
                }
            }
            catch (Exception ex) { Log("Callsign box: hooking Send button failed: " + ex.Message); }
        }

        /// <summary>The "Send" button(s) next to a message box (ChatWindow.SendButton, VSCS textSendButton).</summary>
        private static IEnumerable<Control> FindSendButtons(Control msg)
        {
            var found = new List<Control>();
            for (var p = msg.Parent; p != null && found.Count == 0; p = p.Parent)
            {
                foreach (Control c in p.Controls)
                    if (c != msg && c.Name != null && c.Name.IndexOf("send", StringComparison.OrdinalIgnoreCase) >= 0 && !(c is TextBoxBase))
                        found.Add(c);
                if (p is Form) break;
            }
            return found;
        }

        /// <summary>Prefixes the callsign from the callsign box to the message (no-op if empty or already there).</summary>
        public void ApplyPrefix(TextBoxBase msg)
        {
            try
            {
                var c = cfg();
                string cs = GetCallsign(msg);
                if (c == null || cs == null) return;
                string body = msg.Text.Trim();
                if (body.Length == 0 || StartsWithCallsign(body, cs)) return;
                msg.Text = c.CallsignFormat.Replace("{cs}", cs).Replace("{msg}", body);
                msg.SelectionStart = msg.TextLength;
                Log($"Callsign prefix added: \"{msg.Text}\"");
            }
            catch (Exception ex) { Log("Callsign prefix failed: " + ex.Message); }
        }

        private static bool StartsWithCallsign(string text, string cs)
        {
            if (!text.StartsWith(cs, StringComparison.OrdinalIgnoreCase)) return false;
            return text.Length == cs.Length || !char.IsLetterOrDigit(text[cs.Length]);
        }

        /// <summary>Shifts the message box right and narrows it to make room for the callsign box on the left.</summary>
        private class Binding
        {
            public readonly TextBoxBase Msg;
            public readonly TextField Box;
            private bool adjusting;
            private int setLeft = int.MinValue;
            private int baseLeft;

            private const int Gap = 2;

            public Binding(TextBoxBase msg, TextField box)
            {
                Msg = msg;
                Box = box;
            }

            private int BoxWidth => TextRenderer.MeasureText("WWW0000", Msg.Font).Width + 8;

            public void Relayout()
            {
                if (adjusting || Msg.IsDisposed) return;
                adjusting = true;
                try
                {
                    int w = BoxWidth;
                    if (Msg.Left != setLeft)
                    {
                        // vatSys repositioned the message box itself: make room again based on its new position.
                        baseLeft = Msg.Left;
                        int newWidth = Math.Max(40, Msg.Width - w - Gap);
                        Msg.SetBounds(baseLeft + w + Gap, Msg.Top, newWidth, Msg.Height);
                        setLeft = Msg.Left;
                    }
                    // Width-only changes (window resize / anchoring) keep the left edge, nothing to move.

                    Box.Anchor = (Msg.Anchor & (AnchorStyles.Top | AnchorStyles.Bottom)) | AnchorStyles.Left;
                    Box.SetBounds(baseLeft, Msg.Top, w, Msg.Height);
                }
                finally
                {
                    adjusting = false;
                }
            }
        }
    }
}
