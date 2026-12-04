using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;
using VideoCropper.Models;

namespace VideoCropper.Services;

public static class FfmpegService
{
    public static string FfmpegPath { get; } = Locate("ffmpeg.exe");
    public static string FfprobePath { get; } = Locate("ffprobe.exe");

    static string Locate(string exe)
    {
        var local = Path.Combine(AppContext.BaseDirectory, exe);
        return File.Exists(local) ? local : exe; // sinon : PATH
    }

    internal static string Inv(double v) => v.ToString("0.000", CultureInfo.InvariantCulture);

    internal static ProcessStartInfo Psi(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    static async Task<(int Code, string Out, string Err)> RunAsync(string exe, IEnumerable<string> args)
    {
        using var p = Process.Start(Psi(exe, args))!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await o, await e);
    }

    // ---------------------------------------------------------------- Probe
    static string? S(JsonElement e, string name) =>
        e.ValueKind != JsonValueKind.Undefined && e.TryGetProperty(name, out var p)
            ? (p.ValueKind == JsonValueKind.String ? p.GetString() : p.ToString())
            : null;

    static double D(JsonElement e, string name) =>
        double.TryParse(S(e, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;

    static double ParseRate(string? r)
    {
        if (string.IsNullOrEmpty(r)) return 0;
        var parts = r.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var n) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0)
            return n / d;
        return double.TryParse(r, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    public static async Task<VideoInfo> ProbeAsync(string path)
    {
        var (code, json, err) = await RunAsync(FfprobePath,
            new[] { "-v", "error", "-print_format", "json", "-show_streams", "-show_format", path });
        if (code != 0) throw new InvalidOperationException("ffprobe a échoué :\n" + err);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        JsonElement v = default, a = default;
        foreach (var s in root.GetProperty("streams").EnumerateArray())
        {
            var type = S(s, "codec_type");
            if (type == "video" && v.ValueKind == JsonValueKind.Undefined) v = s;
            else if (type == "audio" && a.ValueKind == JsonValueKind.Undefined) a = s;
        }
        if (v.ValueKind == JsonValueKind.Undefined) throw new InvalidOperationException("Aucun flux vidéo trouvé.");

        var format = root.GetProperty("format");
        double duration = D(format, "duration");
        if (duration <= 0) duration = D(v, "duration");

        double fps = ParseRate(S(v, "avg_frame_rate"));
        if (fps <= 0) fps = ParseRate(S(v, "r_frame_rate"));
        if (fps <= 0) fps = 30;

        double br = D(v, "bit_rate");
        if (br <= 0)
        {
            double total = D(format, "bit_rate");
            double audio = a.ValueKind != JsonValueKind.Undefined ? D(a, "bit_rate") : 0;
            br = Math.Max(0, total - audio);
        }

        static string? Known(string? s) => string.IsNullOrEmpty(s) || s == "unknown" ? null : s;

        return new VideoInfo(
            path,
            S(v, "codec_name") ?? "hevc",
            S(v, "pix_fmt") ?? "yuv420p",
            (int)D(v, "width"), (int)D(v, "height"),
            fps, duration, (long)(br / 1000),
            a.ValueKind != JsonValueKind.Undefined,
            Known(S(v, "color_primaries")), Known(S(v, "color_transfer")), Known(S(v, "color_space")),
            ReadRotation(v),
            ReadCreationTime(format, v));
    }

    /// <summary>
    /// Rotation à appliquer à l'affichage, en degrés horaires (0/90/180/270).
    /// Lit la matrice d'affichage (ffprobe donne l'angle anti-horaire) ou, à défaut, le tag "rotate".
    /// </summary>
    static int ReadRotation(JsonElement v)
    {
        double? deg = null;
        if (v.TryGetProperty("side_data_list", out var sd) && sd.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in sd.EnumerateArray())
            {
                if (item.TryGetProperty("rotation", out _) &&
                    double.TryParse(S(item, "rotation"), NumberStyles.Float, CultureInfo.InvariantCulture, out var r))
                {
                    deg = -r;
                    break;
                }
            }
        }
        if (deg == null && v.TryGetProperty("tags", out var tags) &&
            double.TryParse(S(tags, "rotate"), NumberStyles.Float, CultureInfo.InvariantCulture, out var t))
            deg = t;

        if (deg == null) return 0;
        int q = (int)(Math.Round(deg.Value / 90.0) * 90);
        return ((q % 360) + 360) % 360;
    }

    /// <summary>Date de début d'enregistrement (métadonnée creation_time), en UTC, ou null.</summary>
    static DateTime? ReadCreationTime(JsonElement format, JsonElement v)
    {
        string? s = null;
        if (format.TryGetProperty("tags", out var ft)) s = S(ft, "creation_time");
        if (string.IsNullOrEmpty(s) && v.TryGetProperty("tags", out var vt)) s = S(vt, "creation_time");
        if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto)) return null;
        return dto.Year < 1990 ? null : dto.UtcDateTime; // certaines caméras écrivent 1970 / 1904 quand l'horloge n'est pas réglée
    }

    /// <summary>Filtre FFmpeg pour une rotation horaire de 0/90/180/270°.</summary>
    internal static string? RotateFilter(int rotation) => (((rotation % 360) + 360) % 360) switch
    {
        90 => "transpose=1",
        180 => "transpose=1,transpose=1",
        270 => "transpose=2",
        _ => null
    };

    internal static string Chain(params string?[] parts) => string.Join(",", parts.Where(p => !string.IsNullOrEmpty(p)));

    // ---------------------------------------------------------------- Aperçu
    /// <param name="fast">Seek approximatif (image clé la plus proche, sans décoder jusqu'à la position exacte) : très rapide, idéal pendant le glissement.</param>
    public static async Task<BitmapSource> ExtractFrameAsync(string path, double t, int width, int rotation, bool fast, CancellationToken ct)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error" };
        if (fast) args.Add("-noaccurate_seek");
        args.AddRange(new[]
        {
            "-ss", Inv(t), "-i", path,
            "-frames:v", "1", "-an",
            "-vf", Chain(RotateFilter(rotation), $"scale={width}:-2"),
            "-f", "image2pipe", "-c:v", "bmp", "pipe:1"
        });
        using var p = Process.Start(Psi(FfmpegPath, args))!;
        using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });
        var errTask = p.StandardError.ReadToEndAsync();
        using var ms = new MemoryStream();
        await p.StandardOutput.BaseStream.CopyToAsync(ms);
        await p.WaitForExitAsync();
        ct.ThrowIfCancellationRequested();
        if (ms.Length == 0) throw new InvalidOperationException("Extraction d'image impossible :\n" + await errTask);

        ms.Position = 0;
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    // ---------------------------------------------------------------- Lecture
    /// <summary>
    /// Décode la vidéo en continu (basse résolution, sans audio) à partir de startT et appelle onFrame
    /// au rythme réel. onFrame est appelé dans le contexte de l'appelant (thread UI).
    /// Se termine à la fin de la vidéo ou à l'annulation.
    /// </summary>
    public static async Task PlayAsync(VideoInfo info, double startT, int width, int rotation,
        AudioPlayer? audio, Action<byte[], int, int, double> onFrame, CancellationToken ct)
    {
        var (ow, oh) = info.Oriented(rotation);
        int height = Math.Max(2, (int)Math.Round(width * (double)oh / ow / 2) * 2);
        var args = new[]
        {
            "-hide_banner", "-loglevel", "error", "-hwaccel", "auto",
            "-ss", Inv(startT), "-i", info.Path,
            "-an", "-vf", Chain(RotateFilter(rotation), $"scale={width}:{height}"),
            "-pix_fmt", "bgr24", "-f", "rawvideo", "pipe:1"
        };
        using var p = Process.Start(Psi(FfmpegPath, args))!;
        using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });
        _ = p.StandardError.ReadToEndAsync(); // vider stderr

        var stream = p.StandardOutput.BaseStream;
        int frameSize = width * height * 3;
        var buf = new byte[frameSize];
        var clock = new Stopwatch();
        long n = 0;
        bool first = true;

        // Horloge maîtresse : le son (synchro image/son) ; à défaut, un chronomètre
        double Now() => audio != null ? audio.Position : clock.Elapsed.TotalSeconds;

        while (!ct.IsCancellationRequested)
        {
            int read = 0;
            while (read < frameSize)
            {
                int r = await stream.ReadAsync(buf, read, frameSize - read, ct);
                if (r == 0) return; // fin de la vidéo
                read += r;
            }

            if (first)
            {
                // La 1re image est prête : on démarre le son et l'horloge au même instant
                first = false;
                if (audio != null) await audio.StartAsync(ct);
                clock.Restart();
            }

            double target = n / info.Fps;
            if (Now() - target > 0.25) { n++; continue; } // trop en retard : on saute l'image pour rattraper le son

            double wait;
            while ((wait = target - Now()) > 0.002)
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(wait, 0.02)), ct);

            onFrame(buf, width, height, startT + target);
            n++;
        }
    }

    // ---------------------------------------------------------------- Images clés
    /// <summary>
    /// Temps (relatifs au début de la vidéo, comme -ss) des images clés autour du début et de la fin de la sélection
    /// (±20 s). Null si ffprobe échoue.
    /// </summary>
    static async Task<List<double>?> GetKeyframesAsync(VideoInfo info, double start, double end)
    {
        string Interval(double t) => $"{Inv(Math.Max(0, t - 20))}%+40";

        var (code, output, _) = await RunAsync(FfprobePath, new[]
        {
            "-v", "error", "-select_streams", "v:0",
            "-show_entries", "packet=pts_time,flags:format=start_time",
            "-of", "csv=p=0",
            "-read_intervals", Interval(start) + "," + Interval(end),
            info.Path
        });
        if (code != 0) return null;

        return ParseKeyframeOutput(output);
    }

    /// <summary>Extrait les images clés (temps relatifs, comme -ss) de la sortie CSV de ffprobe (pts_time,flags + start_time).</summary>
    static List<double> ParseKeyframeOutput(string output)
    {
        double offset = 0;                 // start_time du conteneur : ffprobe donne des pts bruts, FFmpeg -ss est relatif
        var keys = new List<double>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(',');
            if (parts.Length == 1)
            {
                if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var st)) offset = st;
                continue;
            }
            if (parts[1].Contains('K') &&
                double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var t))
                keys.Add(t);
        }
        return keys.Select(k => k - offset).ToList();
    }

    /// <summary>
    /// Images clés (temps relatifs) dans [from, to] : ffprobe ne lit que cet intervalle. Annulable (le processus est tué).
    /// Null si ffprobe échoue.
    /// </summary>
    public static async Task<List<double>?> GetKeyframesInRangeAsync(VideoInfo info, double from, double to, CancellationToken ct)
    {
        using var p = Process.Start(Psi(FfprobePath, new[]
        {
            "-v", "error", "-select_streams", "v:0",
            "-show_entries", "packet=pts_time,flags:format=start_time",
            "-of", "csv=p=0",
            "-read_intervals", $"{Inv(Math.Max(0, from))}%+{Inv(Math.Max(0.1, to - from))}",
            info.Path
        }))!;
        using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });
        _ = p.StandardError.ReadToEndAsync();
        string output = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        ct.ThrowIfCancellationRequested();
        return p.ExitCode == 0 ? ParseKeyframeOutput(output) : null;
    }

    /// <summary>
    /// Indique si le début et la fin de la sélection tombent sur des images clés. Seule une coupe alignée sur des images
    /// clés peut être exacte en copie sans ré-encodage (début : on part d'une image clé ; fin : l'image qui suit la fin
    /// est une image clé, ou c'est la fin du fichier).
    /// En cas de doute (ffprobe en échec), renvoie (true, true) pour ne pas bloquer l'export.
    /// </summary>
    public static async Task<(bool StartOnKey, bool EndOnKey)> CheckKeyframesAsync(VideoInfo info, double start, double end)
    {
        double half = 0.5 / info.Fps;
        var keys = await GetKeyframesAsync(info, start, end);
        if (keys == null || keys.Count == 0) return (true, true);

        bool startOk = start <= half || keys.Any(k => Math.Abs(k - start) <= half);
        bool endOk = end >= info.Duration - half || keys.Any(k => Math.Abs(k - end) <= half);
        return (startOk, endOk);
    }

    // ---------------------------------------------------------------- Coupe optimisée (smart cut)
    /// <summary>
    /// Coupe exacte à l'image près en ne ré-encodant que le nécessaire :
    ///   [début → 1re image clé]   ré-encodé (même codec, qualité élevée)
    ///   [1re image clé → dernière image clé ≤ fin]   copié sans perte
    ///   [dernière image clé → fin]   ré-encodé
    /// Les morceaux sont écrits en MPEG-TS (paramètres du flux dans le flux), recollés avec le démuxeur « concat »,
    /// puis ré-emballés en MP4 avec l'audio copié séparément. Tout est exprimé en nombre d'images exact ;
    /// le nombre d'images du fichier final est vérifié. Lève SmartCutException si la méthode ne convient pas
    /// (l'appelant retombe alors sur un ré-encodage complet).
    /// Hypothèse : groupes d'images fermés (cas des caméras GoPro, de la plupart des appareils et téléphones).
    /// </summary>
    public static async Task SmartCutAsync(ExportJob job, IProgress<double> progress, CancellationToken ct)
    {
        var info = job.Info;
        double fps = info.Fps, dt = 1.0 / fps, half = dt / 2;

        if (info.Rotation != 0) throw new SmartCutException("vidéo avec une rotation dans les métadonnées");
        if (!info.PixFmt.StartsWith("yuv420p")) throw new SmartCutException($"format de pixel {info.PixFmt} non pris en charge");
        if (info.VCodec == "h264" && info.PixFmt.Contains("10")) throw new SmartCutException("H.264 10 bits non pris en charge");
        string enc = info.VCodec == "h264" ? "libx264"
                   : info.VCodec == "hevc" ? "libx265"
                   : throw new SmartCutException($"codec {info.VCodec} non pris en charge");

        long iS = (long)Math.Round(job.Start * fps);
        long iE = (long)Math.Round(job.End * fps);
        if (iE <= iS) throw new SmartCutException("sélection vide");

        // --- Images clés : K1 = 1re image clé >= début ; K2 = dernière image clé <= fin (ou fin du fichier)
        var keys = await GetKeyframesAsync(info, job.Start, job.End) ?? throw new SmartCutException("lecture des images clés impossible");
        var keyIdx = keys.Select(k => (long)Math.Round(k * fps)).Distinct().OrderBy(x => x).ToList();

        long iK1 = -1, iK2 = -1;
        foreach (var k in keyIdx) if (k >= iS) { iK1 = k; break; }
        if (job.End >= info.Duration - half) iK2 = iE;
        else foreach (var k in keyIdx) if (k <= iE) iK2 = k;
        if (iK1 < 0 || iK2 < 0 || iK1 >= iK2) throw new SmartCutException("aucun groupe d'images complet dans la sélection");

        long nHead = iK1 - iS, nMid = iK2 - iK1, nTail = iE - iK2;
        bool audio = job.KeepAudio && info.HasAudio;

        string dir = Path.Combine(Path.GetTempPath(), "VideoCropper_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // --- Étapes
            var stages = new List<(List<string> Args, double Seconds, double Weight)>();
            var parts = new List<string>();
            if (nHead > 0)
            {
                string f = Path.Combine(dir, "head.ts");
                parts.Add(f);
                stages.Add((EncodeSegmentArgs(info, enc, iS * dt - half, nHead, f), nHead * dt, nHead * 8.0 + 5));
            }
            {
                string f = Path.Combine(dir, "mid.ts");
                parts.Add(f);
                stages.Add((CopySegmentArgs(info, iK1 * dt + half, nMid, f), nMid * dt, nMid * 0.5 + 10));
            }
            if (nTail > 0)
            {
                string f = Path.Combine(dir, "tail.ts");
                parts.Add(f);
                stages.Add((EncodeSegmentArgs(info, enc, iK2 * dt - half, nTail, f), nTail * dt, nTail * 8.0 + 5));
            }
            string audioFile = Path.Combine(dir, "audio.mka");
            if (audio)
                stages.Add((AudioSegmentArgs(info, iS * dt, (iE - iS) * dt, audioFile), (iE - iS) * dt, 20));

            const double finalWeight = 15;
            double total = stages.Sum(s => s.Weight) + finalWeight, done = 0;
            foreach (var st in stages)
            {
                await RunStageAsync(st.Args, st.Seconds, done / total, (done + st.Weight) / total, progress, ct);
                done += st.Weight;
            }

            // --- Assemblage : concat des morceaux vidéo + audio copié + métadonnées du fichier source
            string list = Path.Combine(dir, "list.txt");
            File.WriteAllLines(list, parts.Select(p => "file '" + p.Replace('\\', '/').Replace("'", "'\\''") + "'"),
                new UTF8Encoding(false));

            var fa = StageHeader();
            fa.AddRange(new[] { "-f", "concat", "-safe", "0", "-i", list });
            int next = 1;
            int audioIn = -1;
            if (audio) { fa.AddRange(new[] { "-i", audioFile }); audioIn = next++; }
            fa.AddRange(new[] { "-i", info.Path });
            int metaIn = next;
            fa.AddRange(new[] { "-map", "0:v:0" });
            if (audio) fa.AddRange(new[] { "-map", audioIn + ":a" });
            fa.AddRange(new[] { "-map_metadata", metaIn.ToString(CultureInfo.InvariantCulture) });
            fa.AddRange(new[] { "-c", "copy", "-avoid_negative_ts", "make_zero", "-movflags", "+faststart" });
            if (info.VCodec == "hevc") fa.AddRange(new[] { "-tag:v", "hvc1" });
            if (info.CreationTimeUtc is DateTime created)
                fa.AddRange(new[]
                {
                    "-metadata",
                    "creation_time=" + created.AddSeconds(job.Start).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture)
                });
            fa.Add(job.Output);

            await RunStageAsync(fa, (iE - iS) * dt, done / total, 1.0, progress, ct);

            // --- Vérification : nombre d'images exact
            long got = await CountVideoPacketsAsync(job.Output);
            long expected = iE - iS;
            if (got >= 0 && Math.Abs(got - expected) > 1)
                throw new SmartCutException($"{got} images obtenues au lieu de {expected}");

            // Garde-fou synchro : l'audio et la vidéo doivent avoir la même durée (à une trame audio près).
            // Un écart signale un son décalé : on laisse l'appelant retomber sur un ré-encodage complet.
            if (audio && await ReadStreamDurationsAsync(job.Output) is { } d && Math.Abs(d.Video - d.Audio) > 0.25)
                throw new SmartCutException($"audio et vidéo désynchronisés (durées {d.Video:0.00} s / {d.Audio:0.00} s)");

            ApplySourceTimestamps(job);
            progress.Report(1);
        }
        catch
        {
            TryDelete(job.Output); // échec ou annulation : pas de fichier partiel
            throw;
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    static List<string> StageHeader() =>
        new() { "-y", "-hide_banner", "-loglevel", "error", "-nostats", "-progress", "pipe:1" };

    /// <summary>Ré-encode `frames` images à partir de `ss` (même codec que la source, qualité élevée), en MPEG-TS.</summary>
    static List<string> EncodeSegmentArgs(VideoInfo info, string enc, double ss, long frames, string output)
    {
        var a = StageHeader();
        a.AddRange(new[]
        {
            "-ss", Inv(Math.Max(0, ss)), "-i", info.Path,
            "-map", "0:v:0", "-an", "-frames:v", frames.ToString(CultureInfo.InvariantCulture),
            "-c:v", enc, "-preset", "medium", "-crf", enc == "libx264" ? "14" : "16",
            "-pix_fmt", info.PixFmt
        });
        if (enc == "libx265") a.AddRange(new[] { "-x265-params", "log-level=error" });
        if (info.ColorPrimaries != null) a.AddRange(new[] { "-color_primaries", info.ColorPrimaries });
        if (info.ColorTransfer != null) a.AddRange(new[] { "-color_trc", info.ColorTransfer });
        if (info.ColorSpace != null) a.AddRange(new[] { "-colorspace", info.ColorSpace });
        a.AddRange(new[] { "-f", "mpegts", output });
        return a;
    }

    /// <summary>Copie `frames` images à partir de l'image clé la plus proche avant `ss`, en MPEG-TS.</summary>
    static List<string> CopySegmentArgs(VideoInfo info, double ss, long frames, string output)
    {
        var a = StageHeader();
        a.AddRange(new[]
        {
            "-ss", Inv(ss), "-i", info.Path,
            "-map", "0:v:0", "-an", "-c:v", "copy", "-frames:v", frames.ToString(CultureInfo.InvariantCulture),
            "-f", "mpegts", output
        });
        return a;
    }

    /// <summary>
    /// Copie l'audio de la sélection d'un seul tenant (évite les raccords audio entre morceaux vidéo).
    /// « -copypriorss 0 » est indispensable : en copie, FFmpeg conserve par défaut les paquets audio situés AVANT
    /// le point de départ (timestamps négatifs). Le « make_zero » de l'assemblage final les rendrait alors audibles
    /// et le son arriverait en avance sur l'image (jusqu'à ~0,5 s quand le début n'est pas une image clé).
    /// </summary>
    static List<string> AudioSegmentArgs(VideoInfo info, double ss, double duration, string output)
    {
        var a = StageHeader();
        a.AddRange(new[]
        {
            "-ss", Inv(Math.Max(0, ss)), "-i", info.Path, "-t", Inv(duration),
            "-map", "0:a", "-vn", "-c:a", "copy", "-copypriorss", "0", "-f", "matroska", output
        });
        return a;
    }

    static async Task RunStageAsync(IEnumerable<string> args, double expectedSeconds, double from, double to,
        IProgress<double> progress, CancellationToken ct)
    {
        using var p = Process.Start(Psi(FfmpegPath, args))!;
        var err = new StringBuilder();
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (err) err.AppendLine(e.Data); };
        p.BeginErrorReadLine();
        using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });

        string? line;
        while ((line = await p.StandardOutput.ReadLineAsync()) != null)
        {
            if (expectedSeconds > 0 && line.StartsWith("out_time_us=") && long.TryParse(line.AsSpan(12), out var us))
                progress.Report(from + (to - from) * Math.Clamp(us / 1e6 / expectedSeconds, 0, 1));
        }
        await p.WaitForExitAsync();

        ct.ThrowIfCancellationRequested();
        if (p.ExitCode != 0)
        {
            string s; lock (err) s = err.ToString().Trim();
            throw new SmartCutException("FFmpeg : " + (s.Length > 400 ? s[^400..] : s));
        }
        progress.Report(to);
    }

    /// <summary>Durées (secondes) du flux vidéo et du flux audio d'un fichier, ou null si ffprobe échoue / flux absent.</summary>
    static async Task<(double Video, double Audio)?> ReadStreamDurationsAsync(string file)
    {
        var (code, output, _) = await RunAsync(FfprobePath, new[]
        {
            "-v", "error", "-show_entries", "stream=codec_type,duration", "-of", "csv=p=0", file
        });
        if (code != 0) return null;

        double? v = null, a = null;
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(',');
            if (parts.Length < 2 ||
                !double.TryParse(parts[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var dur)) continue;
            if (parts[0] == "video") v ??= dur;
            else if (parts[0] == "audio") a ??= dur;
        }
        return v is double vv && a is double aa ? (vv, aa) : null;
    }

    static async Task<long> CountVideoPacketsAsync(string file)
    {
        var (code, output, _) = await RunAsync(FfprobePath, new[]
        {
            "-v", "error", "-select_streams", "v:0", "-count_packets",
            "-show_entries", "stream=nb_read_packets", "-of", "csv=p=0", file
        });
        return code == 0 && long.TryParse(output.Trim(), out var n) ? n : -1;
    }

    // ---------------------------------------------------------------- Forme d'onde
    /// <summary>
    /// Décode l'audio en mono 8 kHz et en tire un pic d'amplitude toutes les 5 ms. Les données sont écrites
    /// au fur et à mesure dans <paramref name="data"/> ; onProgress est appelé environ toutes les 400 ms.
    /// À exécuter hors du thread UI (Task.Run).
    /// </summary>
    public static async Task LoadWaveformAsync(VideoInfo info, WaveformData data, Action onProgress, CancellationToken ct)
    {
        const int Rate = 8000;
        const int SamplesPerBin = Rate / WaveformData.BinsPerSecond; // 40
        var args = new[]
        {
            "-hide_banner", "-loglevel", "error", "-i", info.Path,
            "-vn", "-ac", "1", "-ar", Rate.ToString(CultureInfo.InvariantCulture), "-f", "s16le", "pipe:1"
        };
        using var p = Process.Start(Psi(FfmpegPath, args))!;
        using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });
        _ = p.StandardError.ReadToEndAsync();

        var stream = p.StandardOutput.BaseStream;
        var buf = new byte[1 << 16];
        int have = 0, bin = 0, inBin = 0, max = 0;
        var sw = Stopwatch.StartNew();

        while (true)
        {
            int n = await stream.ReadAsync(buf, have, buf.Length - have, ct);
            if (n == 0) break;
            have += n;

            int usable = have & ~1; // échantillons de 2 octets
            for (int i = 0; i < usable; i += 2)
            {
                int s = (short)(buf[i] | (buf[i + 1] << 8));
                if (s < 0) s = -s;
                if (s > max) max = s;
                if (++inBin == SamplesPerBin)
                {
                    if (bin < data.Peaks.Length) data.Peaks[bin] = (ushort)Math.Min(max, 32767);
                    bin++;
                    inBin = 0;
                    max = 0;
                }
            }
            if (have > usable) buf[0] = buf[usable]; // octet restant
            have -= usable;

            data.Filled = Math.Min(bin, data.Peaks.Length);
            if (sw.ElapsedMilliseconds > 400)
            {
                sw.Restart();
                onProgress();
            }
        }

        if (inBin > 0 && bin < data.Peaks.Length)
        {
            data.Peaks[bin] = (ushort)Math.Min(max, 32767);
            bin++;
        }
        data.Filled = Math.Min(bin, data.Peaks.Length);
        onProgress();
    }

    // ---------------------------------------------------------------- Rembobinage
    /// <summary>
    /// Rembobinage à vitesse réelle : la position recule au rythme de l'horloge, et l'image affichée est celle
    /// de cette position. Les images sont obtenues par extractions (ExtractFrameAsync) lancées en parallèle,
    /// ce qui donne un affichage moins fluide qu'une lecture normale mais démarre immédiatement.
    /// onFrame est appelé dans le contexte de l'appelant (thread UI), avec des positions strictement décroissantes.
    /// </summary>
    public static async Task RewindAsync(VideoInfo info, double startT, int width, int rotation,
        Action<BitmapSource, double> onFrame, CancellationToken ct)
    {
        const int Workers = 3;
        var clock = Stopwatch.StartNew();
        double lastShown = startT;
        double latency = 0.3;        // estimation du temps d'extraction (moyenne glissante)
        double halfFrame = 0.5 / info.Fps;
        bool done = false;

        async Task Worker(int index)
        {
            await Task.Delay(index * 120, ct); // décale les extractions pour obtenir des images à intervalles réguliers
            while (!done && !ct.IsCancellationRequested)
            {
                double began = clock.Elapsed.TotalSeconds;
                // On vise l'endroit où en sera la lecture quand l'image arrivera
                double target = Math.Max(0, startT - began - latency);

                var bmp = await ExtractFrameAsync(info.Path, target, width, rotation, false, ct);

                latency = 0.7 * latency + 0.3 * (clock.Elapsed.TotalSeconds - began);
                // Les extractions parallèles peuvent arriver dans le désordre : on n'affiche que ce qui recule
                if (target < lastShown - halfFrame)
                {
                    lastShown = target;
                    onFrame(bmp, target);
                }
                if (target <= 0) done = true;
            }
        }

        await Task.WhenAll(Enumerable.Range(0, Workers).Select(Worker));
    }

    // ---------------------------------------------------------------- Encodeurs
    public static async Task<List<string>> DetectEncodersAsync()
    {
        var (_, all, _) = await RunAsync(FfmpegPath, new[] { "-hide_banner", "-encoders" });
        var software = new[] { "libx265", "libx264" };
        var hardware = new[] { "hevc_nvenc", "h264_nvenc", "hevc_qsv", "h264_qsv", "hevc_amf", "h264_amf" };

        var result = software.Where(e => all.Contains(" " + e + " ")).ToList();

        // Les encodeurs matériels sont listés même sans GPU compatible : on les teste réellement.
        var tests = hardware.Where(e => all.Contains(" " + e + " ")).Select(async e =>
        {
            var (code, _, _) = await RunAsync(FfmpegPath, new[]
            {
                "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "color=black:s=640x360:d=0.2",
                "-c:v", e, "-f", "null", "-"
            });
            return code == 0 ? e : null;
        }).ToList();
        foreach (var r in await Task.WhenAll(tests))
            if (r != null) result.Add(r);
        return result;
    }

    static bool IsHevc(string e) => e.Contains("265") || e.Contains("hevc");

    public static string ResolveAuto(VideoInfo info, IReadOnlyCollection<string> available)
    {
        bool h264 = info.VCodec == "h264";
        string want = h264 ? "libx264" : "libx265";
        if (available.Contains(want)) return want;
        return available.FirstOrDefault(e => IsHevc(e) != h264) ?? available.FirstOrDefault() ?? want;
    }

    // ---------------------------------------------------------------- Débit
    public static long? TargetBitrateKbps(VideoInfo i, int outW, int outH, RateMode mode, double value)
    {
        switch (mode)
        {
            case RateMode.Quality: return null;
            case RateMode.CustomMbps: return (long)(value * 1000);
            case RateMode.Same: return i.BitrateKbps > 0 ? i.BitrateKbps : null;
            default:
                if (i.BitrateKbps <= 0) return null;
                double ratio = (double)outW * outH / ((double)i.Width * i.Height);
                return Math.Max(1500, (long)(i.BitrateKbps * ratio));
        }
    }

    static (int W, int H) OutputSize(ExportJob j) =>
        j.OutW > 0 && j.OutH > 0 ? (j.OutW, j.OutH)
        : j.Crop is { } c ? (c.Width, c.Height)
        : (j.Info.Width, j.Info.Height);

    // ---------------------------------------------------------------- Export
    public static List<string> BuildArgs(ExportJob j)
    {
        var a = new List<string>
        {
            "-y", "-hide_banner", "-nostats", "-progress", "pipe:1",
            "-ss", Inv(j.Start), "-i", j.Info.Path, "-t", Inv(j.End - j.Start),
            "-map", "0:v:0"
        };
        if (j.KeepAudio && j.Info.HasAudio) { a.Add("-map"); a.Add("0:a?"); a.AddRange(new[] { "-c:a", "copy" }); }
        else a.Add("-an");
        a.AddRange(new[] { "-map_metadata", "0", "-movflags", "+faststart" });

        if (j.Encoder == "copy")
        {
            a.AddRange(new[] { "-c:v", "copy", "-avoid_negative_ts", "make_zero" });
            if (j.Info.VCodec == "hevc") a.AddRange(new[] { "-tag:v", "hvc1" });
        }
        else
        {
            string enc = j.Encoder;

            // FFmpeg applique d'abord seul la rotation des métadonnées (autorotate) ; ensuite :
            // rotation choisie → recadrage (coordonnées de l'image affichée) → redimensionnement.
            var vf = new List<string>();
            var rf = RotateFilter(j.Rotation);
            if (rf != null) vf.Add(rf);
            if (j.Crop is { } c) vf.Add($"crop={c.Width}:{c.Height}:{c.X}:{c.Y}");
            if (j.OutW > 0 && j.OutH > 0) vf.Add($"scale={j.OutW}:{j.OutH}:flags=lanczos");
            if (vf.Count > 0) a.AddRange(new[] { "-vf", string.Join(",", vf) });
            // L'image est déjà redressée : on évite toute double rotation à la lecture
            a.AddRange(new[] { "-metadata:s:v:0", "rotate=0" });

            a.AddRange(new[] { "-c:v", enc });

            bool nvenc = enc.EndsWith("_nvenc"), qsv = enc.EndsWith("_qsv"), amf = enc.EndsWith("_amf");
            bool hw = nvenc || qsv || amf;
            bool h264 = enc.Contains("264");
            bool ten = j.Info.PixFmt.Contains("10");

            // Format de pixel
            string pix;
            if (h264 && ten) pix = "yuv420p";
            else if (hw) pix = ten ? "p010le" : (nvenc ? "yuv420p" : "nv12");
            else pix = j.Info.PixFmt.StartsWith("yuv420p") ? j.Info.PixFmt : "yuv420p";
            a.AddRange(new[] { "-pix_fmt", pix });

            // Débit / qualité
            var (ow, oh) = OutputSize(j);
            long? kbps = TargetBitrateKbps(j.Info, ow, oh, j.Mode, j.Value);
            bool quality = j.Mode == RateMode.Quality || kbps == null;
            double q = j.Mode == RateMode.Quality ? j.Value : 20;
            string qs = q.ToString("0.#", CultureInfo.InvariantCulture);

            if (nvenc)
            {
                a.AddRange(new[] { "-preset", "p5" });
                if (quality) a.AddRange(new[] { "-rc", "vbr", "-cq", qs, "-b:v", "0" });
                else a.AddRange(new[] { "-b:v", kbps + "k" });
            }
            else if (qsv)
            {
                if (quality) a.AddRange(new[] { "-global_quality", qs });
                else a.AddRange(new[] { "-b:v", kbps + "k" });
            }
            else if (amf)
            {
                if (quality) a.AddRange(new[] { "-rc", "cqp", "-qp_i", qs, "-qp_p", qs, "-qp_b", qs });
                else a.AddRange(new[] { "-b:v", kbps + "k" });
            }
            else
            {
                a.AddRange(new[] { "-preset", "medium" });
                if (quality) a.AddRange(new[] { "-crf", qs });
                else a.AddRange(new[] { "-b:v", kbps + "k" });
            }

            if (IsHevc(enc)) a.AddRange(new[] { "-tag:v", "hvc1" });

            // Conserver les informations colorimétriques (HLG, BT.2020, …)
            if (j.Info.ColorPrimaries != null) a.AddRange(new[] { "-color_primaries", j.Info.ColorPrimaries });
            if (j.Info.ColorTransfer != null) a.AddRange(new[] { "-color_trc", j.Info.ColorTransfer });
            if (j.Info.ColorSpace != null) a.AddRange(new[] { "-colorspace", j.Info.ColorSpace });
        }

        // Date de début interne du clip = début d'origine + temps retiré au début
        if (j.Info.CreationTimeUtc is DateTime created)
            a.AddRange(new[]
            {
                "-metadata",
                "creation_time=" + created.AddSeconds(j.Start).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture)
            });

        a.Add(j.Output);
        return a;
    }

    public static async Task ExportAsync(ExportJob job, IProgress<double> progress, CancellationToken ct)
    {
        var args = BuildArgs(job);
        double total = Math.Max(0.001, job.End - job.Start);

        using var p = Process.Start(Psi(FfmpegPath, args))!;
        var err = new StringBuilder();
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (err) err.AppendLine(e.Data); };
        p.BeginErrorReadLine();
        using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });

        string? line;
        while ((line = await p.StandardOutput.ReadLineAsync()) != null)
        {
            if (line.StartsWith("out_time_us=") && long.TryParse(line.AsSpan(12), out var us))
                progress.Report(Math.Clamp(us / 1e6 / total, 0, 1));
        }
        await p.WaitForExitAsync();

        if (ct.IsCancellationRequested)
        {
            TryDelete(job.Output);
            throw new OperationCanceledException(ct);
        }
        if (p.ExitCode != 0)
        {
            TryDelete(job.Output);
            string s; lock (err) s = err.ToString();
            throw new InvalidOperationException("FFmpeg a échoué :\n" + (s.Length > 1500 ? s[^1500..] : s));
        }
        ApplySourceTimestamps(job);
        progress.Report(1);
    }

    /// <summary>
    /// Donne au fichier créé la date/heure du fichier source, corrigée du temps retiré.
    ///  - date du fichier = DÉBUT de la vidéo  → source + temps retiré au début
    ///  - date du fichier = FIN de la vidéo    → source − temps retiré à la fin
    /// (appareils photo / caméras : la date de modification est en général celle de la fin d'enregistrement)
    /// Le cas est détecté avec la métadonnée creation_time ; sans elle, on suppose que la date = début.
    /// </summary>
    static void ApplySourceTimestamps(ExportJob job)
    {
        try
        {
            var info = job.Info;
            DateTime mtime = File.GetLastWriteTimeUtc(info.Path);
            double shiftSeconds = FileDateIsEnd(info, mtime) ? job.End - info.Duration : job.Start;
            DateTime t = mtime.AddSeconds(shiftSeconds);
            File.SetCreationTimeUtc(job.Output, t);
            File.SetLastWriteTimeUtc(job.Output, t);
        }
        catch { /* la date du fichier n'est pas critique */ }
    }

    static bool FileDateIsEnd(VideoInfo info, DateTime mtimeUtc)
    {
        if (info.CreationTimeUtc is not DateTime start) return false;
        double dStart = Math.Abs((mtimeUtc - start).TotalSeconds);
        double dEnd = Math.Abs((mtimeUtc - start.AddSeconds(info.Duration)).TotalSeconds);
        return dEnd <= 300 && dEnd < dStart; // proche (5 min) de la fin d'enregistrement et plus proche de la fin que du début
    }

    static void TryDelete(string path) { try { File.Delete(path); } catch { } }
}
