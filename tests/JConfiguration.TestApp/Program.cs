using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

// Processo innocuo per le prove. Opzioni:
//   --title X        titolo finestra        --ignore-close   rifiuta WM_CLOSE
//   --spawn EXE      avvia un figlio        --exit-after MS  termina da solo
//   --no-window      nessuna finestra       --audio-after MS  apre una sessione audio silenziosa
string? Arg(string n) { int i = Array.IndexOf(args, n); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }

if (Arg("--spawn") is { } child) Process.Start(new ProcessStartInfo(child, Arg("--spawn-args") ?? "") { UseShellExecute = false });
int exitAfter = int.TryParse(Arg("--exit-after"), out var ms) ? ms : 0;
if (args.Contains("--no-window")) { Thread.Sleep(exitAfter > 0 ? exitAfter : 60_000); return; }

if (int.TryParse(Arg("--audio-after"), out var audioAfter))
{
    // Un secondo di silenzio in ciclo: apre una sessione audio senza emettere suoni.
    var wav = new MemoryStream();
    var w = new BinaryWriter(wav);
    w.Write("RIFF"u8); w.Write(36 + 88200); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
    w.Write(44100); w.Write(88200); w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(88200); w.Write(new byte[88200]);
    new Thread(() => { Thread.Sleep(audioAfter); wav.Position = 0; new System.Media.SoundPlayer(wav).PlayLooping(); }) { IsBackground = true }.Start();
}
using var form = new Form { Text = Arg("--title") ?? "JConfiguration TestApp", Size = new Size(320, 120), StartPosition = FormStartPosition.Manual, Location = new Point(40, 40), ShowInTaskbar = false };
if (args.Contains("--ignore-close")) form.FormClosing += (_, e) => e.Cancel = true;
if (exitAfter > 0) { var t = new System.Windows.Forms.Timer { Interval = exitAfter }; t.Tick += (_, _) => Environment.Exit(0); t.Start(); }
Application.Run(form);
