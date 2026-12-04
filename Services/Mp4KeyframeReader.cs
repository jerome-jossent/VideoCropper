using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace VideoCropper.Services;

/// <summary>
/// Lit directement la table des images clés (boîte « stss ») d'un fichier MP4 / MOV.
/// Seule la boîte « moov » (l'index du fichier, quelques Mo) est lue : c'est instantané même sur un fichier de
/// plusieurs Go, contrairement à ffprobe qui doit parcourir tous les paquets vidéo.
/// Les temps sont exprimés relativement à la première image affichée, comme avec FFmpeg (-ss).
/// </summary>
public static class Mp4KeyframeReader
{
    const long MaxMoovBytes = 512L * 1024 * 1024;

    /// <summary>
    /// Temps (secondes) des images clés de la première piste vidéo, ou null si le fichier n'est pas un MP4/MOV
    /// classique (MKV, AVI, MP4 fragmenté…) ou si l'index est illisible : l'appelant utilise alors ffprobe.
    /// </summary>
    public static List<double>? Read(string path)
    {
        try
        {
            byte[]? moov = ReadMoov(path);
            return moov == null ? null : ParseMoov(moov);
        }
        catch
        {
            return null;
        }
    }

    // ------------------------------------------------------------ Lecture de la boîte « moov »
    static byte[]? ReadMoov(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var hdr = new byte[16];
        long pos = 0, len = fs.Length;

        while (pos + 8 <= len)
        {
            fs.Seek(pos, SeekOrigin.Begin);
            if (fs.Read(hdr, 0, 8) < 8) return null;

            long size = U32(hdr, 0);
            string type = Encoding.ASCII.GetString(hdr, 4, 4);
            int headerSize = 8;
            if (size == 1) // taille sur 64 bits
            {
                if (fs.Read(hdr, 8, 8) < 8) return null;
                size = (long)U64(hdr, 8);
                headerSize = 16;
            }
            else if (size == 0) size = len - pos; // jusqu'à la fin du fichier
            if (size < headerSize) return null;

            if (type == "moov")
            {
                long payload = size - headerSize;
                if (payload <= 0 || payload > MaxMoovBytes) return null;
                var buf = new byte[payload];
                int read = 0;
                while (read < payload)
                {
                    int r = fs.Read(buf, read, (int)(payload - read));
                    if (r <= 0) return null;
                    read += r;
                }
                return buf;
            }
            pos += size; // on saute « mdat » et les autres boîtes sans les lire
        }
        return null;
    }

    // ------------------------------------------------------------ Analyse
    static List<double>? ParseMoov(byte[] b)
    {
        foreach (var trak in Boxes(b, 0, b.Length))
        {
            if (trak.Type != "trak") continue;

            string? handler = null;
            uint timescale = 0;
            (int S, int E)? stbl = null;

            foreach (var mdia in Boxes(b, trak.Start, trak.End))
            {
                if (mdia.Type != "mdia") continue;
                foreach (var c in Boxes(b, mdia.Start, mdia.End))
                {
                    if (c.Type == "mdhd")
                        timescale = b[c.Start] == 1 ? U32(b, c.Start + 20) : U32(b, c.Start + 12);
                    else if (c.Type == "hdlr")
                        handler = Encoding.ASCII.GetString(b, c.Start + 8, 4);
                    else if (c.Type == "minf")
                        foreach (var m in Boxes(b, c.Start, c.End))
                            if (m.Type == "stbl") stbl = (m.Start, m.End);
                }
            }

            if (handler != "vide" || stbl == null || timescale == 0) continue;
            return ParseStbl(b, stbl.Value.S, stbl.Value.E, timescale);
        }
        return null;
    }

    static List<double>? ParseStbl(byte[] b, int start, int end, uint timescale)
    {
        int stts = -1, ctts = -1, stss = -1; // début de la charge utile de chaque table
        foreach (var x in Boxes(b, start, end))
        {
            if (x.Type == "stts") stts = x.Start;
            else if (x.Type == "ctts") ctts = x.Start;
            else if (x.Type == "stss") stss = x.Start;
        }
        // Sans table « stss », toutes les images sont des images clés (vidéo intra) : on laisse ffprobe décider
        if (stts < 0 || stss < 0) return null;

        uint syncCount = U32(b, stss + 4);
        if (syncCount == 0) return null;
        var sync = new long[syncCount];
        for (int i = 0; i < sync.Length; i++) sync[i] = U32(b, stss + 8 + 4 * i);

        // Durées (stts) -> instant de décodage (dts) de chaque image clé
        var dts = new long[sync.Length];
        {
            uint runs = U32(b, stts + 4);
            long idx = 1, t = 0;
            int si = 0;
            for (uint r = 0; r < runs && si < sync.Length; r++)
            {
                long cnt = U32(b, stts + 8 + 8 * (int)r);
                long delta = U32(b, stts + 12 + 8 * (int)r);
                while (si < sync.Length && sync[si] < idx + cnt)
                {
                    dts[si] = t + (sync[si] - idx) * delta;
                    si++;
                }
                t += cnt * delta;
                idx += cnt;
            }
            if (si < sync.Length) return null; // table incohérente
        }

        // Décalages de composition (ctts, images B) -> instant d'affichage (pts) = dts + décalage
        var offset = new long[sync.Length];
        long firstOffset = 0; // décalage de la 1re image : c'est elle qui définit le temps 0
        if (ctts >= 0)
        {
            uint runs = U32(b, ctts + 4);
            long idx = 1;
            int si = 0;
            for (uint r = 0; r < runs && si < sync.Length; r++)
            {
                long cnt = U32(b, ctts + 8 + 8 * (int)r);
                long o = I32(b, ctts + 12 + 8 * (int)r);
                if (r == 0) firstOffset = o;
                while (si < sync.Length && sync[si] < idx + cnt)
                {
                    offset[si] = o;
                    si++;
                }
                idx += cnt;
            }
        }

        var keys = new List<double>(sync.Length);
        for (int i = 0; i < sync.Length; i++)
            keys.Add((dts[i] + offset[i] - firstOffset) / (double)timescale);
        return keys;
    }

    // ------------------------------------------------------------ Utilitaires
    static List<(string Type, int Start, int End)> Boxes(byte[] b, int start, int end)
    {
        var list = new List<(string, int, int)>();
        int p = start;
        while (p + 8 <= end)
        {
            long size = U32(b, p);
            string type = Encoding.ASCII.GetString(b, p + 4, 4);
            int header = 8;
            if (size == 1)
            {
                if (p + 16 > end) break;
                size = (long)U64(b, p + 8);
                header = 16;
            }
            else if (size == 0) size = end - p;
            if (size < header || p + size > end) break;
            list.Add((type, p + header, (int)(p + size)));
            p += (int)size;
        }
        return list;
    }

    static uint U32(byte[] b, int o) => (uint)(b[o] << 24 | b[o + 1] << 16 | b[o + 2] << 8 | b[o + 3]);
    static int I32(byte[] b, int o) => (int)U32(b, o);
    static ulong U64(byte[] b, int o) => ((ulong)U32(b, o) << 32) | U32(b, o + 4);
}
