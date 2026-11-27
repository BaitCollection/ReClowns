// ReClowns — список останніх кліпів, їх тривалість і превʼю.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ReClowns
{
    internal sealed class ClipInfo
    {
        public string Path;
        public string Game;
        public DateTime Time;
        public long Size;
        public double Duration;     // секунди, 0 — невідомо
    }

    internal static class Clips
    {
        public static List<ClipInfo> Recent(string root, int max)
        {
            List<ClipInfo> list = new List<ClipInfo>();
            try
            {
                if (!Directory.Exists(root)) return list;
                List<FileInfo> files = new List<FileInfo>();
                foreach (string f in Directory.GetFiles(root, "*.mp4", SearchOption.AllDirectories))
                {
                    try { files.Add(new FileInfo(f)); } catch { }
                }
                files.Sort(delegate(FileInfo a, FileInfo b) { return b.LastWriteTime.CompareTo(a.LastWriteTime); });
                for (int i = 0; i < files.Count && list.Count < max; i++)
                {
                    FileInfo fi = files[i];
                    ClipInfo c = new ClipInfo();
                    c.Path = fi.FullName;
                    c.Time = fi.LastWriteTime;
                    c.Size = fi.Length;
                    string dir = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(fi.FullName));
                    c.Game = string.Equals(System.IO.Path.GetFullPath(fi.DirectoryName).TrimEnd('\\'), System.IO.Path.GetFullPath(root).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ? "" : dir;
                    c.Duration = Mp4Duration(fi.FullName);
                    list.Add(c);
                }
            }
            catch (Exception ex)
            {
                Log.Write("Список кліпів: " + ex.Message);
            }
            return list;
        }

        // ---------- тривалість MP4 (атом moov/mvhd) ----------

        public static double Mp4Duration(string path)
        {
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long moov = FindBox(fs, 0, fs.Length, "moov");
                    if (moov < 0) return 0;
                    fs.Position = moov;
                    long moovSize = ReadBoxSize(fs);
                    long mvhd = FindBox(fs, moov + 8, moov + moovSize, "mvhd");
                    if (mvhd < 0) return 0;
                    fs.Position = mvhd + 8;
                    int version = fs.ReadByte();
                    fs.Position += 3;
                    long timescale, duration;
                    if (version == 1)
                    {
                        fs.Position += 16;
                        timescale = ReadUInt(fs, 4);
                        duration = ReadUInt(fs, 8);
                    }
                    else
                    {
                        fs.Position += 8;
                        timescale = ReadUInt(fs, 4);
                        duration = ReadUInt(fs, 4);
                    }
                    return timescale > 0 ? (double)duration / timescale : 0;
                }
            }
            catch
            {
                return 0;
            }
        }

        private static long ReadUInt(Stream s, int bytes)
        {
            long v = 0;
            for (int i = 0; i < bytes; i++)
            {
                int b = s.ReadByte();
                if (b < 0) throw new EndOfStreamException();
                v = (v << 8) | (uint)b;
            }
            return v;
        }

        private static long ReadBoxSize(Stream s)
        {
            long start = s.Position;
            long size = ReadUInt(s, 4);
            s.Position = start + 4;
            s.Position += 4;
            if (size == 1) size = ReadUInt(s, 8);
            s.Position = start;
            return size;
        }

        private static long FindBox(Stream s, long from, long to, string type)
        {
            long pos = from;
            byte[] t = new byte[4];
            while (pos + 8 <= to)
            {
                s.Position = pos;
                long size = ReadUInt(s, 4);
                s.Read(t, 0, 4);
                string name = Encoding.ASCII.GetString(t);
                if (size == 1) size = ReadUInt(s, 8);
                else if (size == 0) size = to - pos;
                if (size < 8) return -1;
                if (name == type) return pos;
                pos += size;
            }
            return -1;
        }

        // ---------- превʼю ----------

        private static string ThumbDir
        {
            get { return System.IO.Path.Combine(Settings.LocalDir, "thumbs"); }
        }

        private static string ThumbPath(ClipInfo c)
        {
            string key = c.Path.ToLowerInvariant() + "|" + c.Size + "|" + c.Time.Ticks;
            using (MD5 md5 = MD5.Create())
            {
                byte[] h = md5.ComputeHash(Encoding.UTF8.GetBytes(key));
                return System.IO.Path.Combine(ThumbDir, BitConverter.ToString(h).Replace("-", "").Substring(0, 20) + ".jpg");
            }
        }

        /// Повертає превʼю (створює через ffmpeg, якщо ще немає). Може бути null.
        public static Image Thumbnail(ClipInfo c)
        {
            try
            {
                string tp = ThumbPath(c);
                if (!File.Exists(tp))
                {
                    string ff = Recorder.FfmpegPath;
                    if (ff == null) return null;
                    Directory.CreateDirectory(ThumbDir);
                    double at = c.Duration > 2 ? Math.Min(c.Duration / 2, 5) : 0;
                    string args = "-hide_banner -loglevel error -y -ss " + at.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
                        + " -i \"" + c.Path + "\" -frames:v 1 -vf scale=480:-2 -q:v 4 \"" + tp + "\"";
                    ProcessStartInfo psi = new ProcessStartInfo(ff, args);
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.RedirectStandardError = true;
                    using (Process p = Process.Start(psi))
                    {
                        Native.AttachToKillJob(p.Handle);
                        p.StandardError.ReadToEnd();
                        p.WaitForExit(15000);
                    }
                    if (!File.Exists(tp)) return null;
                }
                using (FileStream fs = new FileStream(tp, FileMode.Open, FileAccess.Read))
                using (Image img = Image.FromStream(fs))
                    return new Bitmap(img);
            }
            catch (Exception ex)
            {
                Log.Write("Превʼю " + c.Path + ": " + ex.Message);
                return null;
            }
        }

        /// Видаляє старі превʼю, щоб папка не росла.
        public static void CleanupThumbs(int keep)
        {
            try
            {
                if (!Directory.Exists(ThumbDir)) return;
                List<FileInfo> files = new List<FileInfo>();
                foreach (string f in Directory.GetFiles(ThumbDir, "*.jpg")) files.Add(new FileInfo(f));
                if (files.Count <= keep) return;
                files.Sort(delegate(FileInfo a, FileInfo b) { return b.LastAccessTime.CompareTo(a.LastAccessTime); });
                for (int i = keep; i < files.Count; i++)
                {
                    try { files[i].Delete(); } catch { }
                }
            }
            catch
            {
            }
        }

        public static string FormatSize(long bytes)
        {
            if (bytes >= 1L << 30) return (bytes / (double)(1L << 30)).ToString("0.0") + " ГБ";
            return Math.Max(1, bytes >> 20) + " МБ";
        }

        public static string FormatDuration(double sec)
        {
            int s = (int)Math.Round(sec);
            if (s <= 0) return "";
            return (s / 60) + ":" + (s % 60).ToString("00");
        }
    }
}
