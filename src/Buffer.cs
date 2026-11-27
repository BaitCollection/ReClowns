// ReClowns — кільцевий буфер.
// ffmpeg віддає один безперервний потік: MPEG-TS (H.264 / HEVC) або фрагментований MP4 (AV1).
// Чанкер ріже його на шматки по ключових кадрах і запам'ятовує справжній час початку кожного шматка,
// а сховище тримає шматки в пам'яті (RamStore) або у файлах на диску (DiskStore).
// Завдяки міткам часу кліп має рівно ту довжину, що в налаштуваннях, хоч би як часто відеокарта ставила ключові кадри.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace ReClowns
{
    internal static class Pts
    {
        public const long Hz = 90000;
        private const long Wrap = 1L << 33;

        /// Різниця end − start у 90 кГц з урахуванням переповнення 33-бітного лічильника.
        public static long Diff(long end, long start)
        {
            long d = end - start;
            if (d < -Wrap / 2) d += Wrap;
            return d;
        }
    }

    internal interface IChunkStore : IDisposable
    {
        /// pts — час початку шматка (90 кГц) або −1, якщо невідомо.
        void Add(byte[] data, int length, long pts);
        int Count { get; }
        long TotalChunks { get; }        // скільки шматків додано за всю сесію (для очікування наступного)
        long Bytes { get; }
        /// Залишити стільки шматків, щоб покрити seconds до моменту endPts (або maxCount, якщо часу немає).
        void Trim(double seconds, long endPts, int maxCount);
        /// Записує шматки, що покривають останні seconds до endPts. Повертає фактичну тривалість у секундах.
        double WriteLast(double seconds, long endPts, double fallbackChunkSeconds, Stream output);
    }

    /// Спільна логіка вибору шматків за часом.
    internal abstract class ChunkStoreBase : IChunkStore
    {
        protected sealed class Entry
        {
            public byte[] Data;      // для ОЗУ
            public string Path;      // для диска
            public int Length;
            public long Pts;
        }

        protected readonly List<Entry> Entries = new List<Entry>();
        protected readonly object Lock = new object();
        private long _bytes, _total;

        protected abstract Entry Make(byte[] data, int length, long index);
        protected abstract void Drop(Entry e);
        protected abstract void WriteEntry(Entry e, Stream output);

        public void Add(byte[] data, int length, long pts)
        {
            long idx;
            lock (Lock) idx = _total;
            Entry e = Make(data, length, idx);
            e.Pts = pts;
            e.Length = length;
            lock (Lock)
            {
                Entries.Add(e);
                _bytes += length;
                _total++;
            }
        }

        public int Count { get { lock (Lock) return Entries.Count; } }
        public long TotalChunks { get { lock (Lock) return _total; } }
        public long Bytes { get { lock (Lock) return _bytes; } }

        public void Trim(double seconds, long endPts, int maxCount)
        {
            List<Entry> drop = new List<Entry>();
            lock (Lock)
            {
                long need = (long)(seconds * Pts.Hz);
                // викидаємо найстаріший, поки без нього ще вистачає на потрібну довжину
                while (Entries.Count > 2)
                {
                    bool byTime = endPts >= 0 && Entries[1].Pts >= 0 && Pts.Diff(endPts, Entries[1].Pts) >= need;
                    bool byCount = (endPts < 0 || Entries[1].Pts < 0) && Entries.Count > maxCount;
                    if (!byTime && !byCount) break;
                    drop.Add(Entries[0]);
                    _bytes -= Entries[0].Length;
                    Entries.RemoveAt(0);
                }
                // запобіжник: не більше ніж удвічі від потрібного (якщо мітки часу «зламались»)
                while (Entries.Count > Math.Max(4, maxCount * 2))
                {
                    drop.Add(Entries[0]);
                    _bytes -= Entries[0].Length;
                    Entries.RemoveAt(0);
                }
            }
            foreach (Entry e in drop) Drop(e);
        }

        public double WriteLast(double seconds, long endPts, double fallbackChunkSeconds, Stream output)
        {
            List<Entry> list = new List<Entry>();
            double duration = 0;
            lock (Lock)
            {
                if (Entries.Count == 0) return 0;
                int start = -1;
                long need = (long)((seconds - 0.5) * Pts.Hz);   // допуск пів секунди — щоб не брати зайвий шматок
                if (endPts >= 0)
                {
                    for (int i = Entries.Count - 1; i >= 0; i--)
                    {
                        if (Entries[i].Pts < 0) { start = -1; break; }
                        start = i;
                        if (Pts.Diff(endPts, Entries[i].Pts) >= need) break;
                    }
                }
                if (start >= 0)
                {
                    duration = Pts.Diff(endPts, Entries[start].Pts) / (double)Pts.Hz;
                }
                else
                {
                    // міток часу немає — рахуємо шматки
                    int n = (int)Math.Ceiling(seconds / Math.Max(0.1, fallbackChunkSeconds));
                    start = Math.Max(0, Entries.Count - n);
                    duration = (Entries.Count - start) * fallbackChunkSeconds;
                }
                for (int i = start; i < Entries.Count; i++) list.Add(Entries[i]);
            }
            foreach (Entry e in list)
            {
                try { WriteEntry(e, output); }
                catch (FileNotFoundException) { }
            }
            return duration;
        }

        public virtual void Dispose()
        {
            List<Entry> all;
            lock (Lock)
            {
                all = new List<Entry>(Entries);
                Entries.Clear();
                _bytes = 0;
            }
            foreach (Entry e in all) Drop(e);
        }
    }

    // ---------------- ОЗУ ----------------
    internal sealed class RamStore : ChunkStoreBase
    {
        protected override Entry Make(byte[] data, int length, long index)
        {
            Entry e = new Entry();
            e.Data = new byte[length];
            Buffer.BlockCopy(data, 0, e.Data, 0, length);
            return e;
        }

        protected override void Drop(Entry e)
        {
            e.Data = null;
        }

        protected override void WriteEntry(Entry e, Stream output)
        {
            byte[] d = e.Data;
            if (d != null) output.Write(d, 0, d.Length);
        }
    }

    // ---------------- диск (SSD) ----------------
    internal sealed class DiskStore : ChunkStoreBase
    {
        private readonly string _dir;

        public DiskStore(string dir)
        {
            _dir = dir;
            Directory.CreateDirectory(dir);
        }

        protected override Entry Make(byte[] data, int length, long index)
        {
            Entry e = new Entry();
            e.Path = Path.Combine(_dir, "seg_" + index.ToString("00000000", CultureInfo.InvariantCulture) + ".bin");
            using (FileStream fs = new FileStream(e.Path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16))
                fs.Write(data, 0, length);
            return e;
        }

        protected override void Drop(Entry e)
        {
            try { File.Delete(e.Path); } catch { }
        }

        protected override void WriteEntry(Entry e, Stream output)
        {
            using (FileStream src = new FileStream(e.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
                src.CopyTo(output, 1 << 16);
        }

        public override void Dispose()
        {
            base.Dispose();
            try { Directory.Delete(_dir, true); } catch { }
        }
    }

    // ---------------- спільний інтерфейс чанкерів ----------------
    internal interface IStreamChunker
    {
        void Feed(byte[] data, int length);
        /// Заголовок потоку, який ставиться на початок кожного кліпу (PAT/PMT або ftyp+moov).
        byte[] Header { get; }
        /// Час початку шматка, що зараз накопичується (= кінець останнього готового), 90 кГц; −1 — невідомо.
        long LastKeyPts { get; }
        /// Формат для ffmpeg при перепаковці кліпу: "mpegts" або "mp4".
        string Format { get; }
        Action<byte[], int> ChunkWritten { get; set; }
    }

    // ---------------- розбір MPEG-TS ----------------
    internal sealed class TsChunker : IStreamChunker
    {
        private const int P = 188;
        private readonly IChunkStore _store;
        private readonly byte[] _pending = new byte[P];
        private int _pendingLen;

        private byte[] _chunk = new byte[4 << 20];
        private int _chunkLen;
        private bool _started;          // перший ключовий кадр уже був
        private long _chunkPts = -1;
        private volatile bool _hasLastPts;
        private long _lastPts = -1;

        private int _pmtPid = -1;
        private int _videoPid = -1;
        private readonly byte[] _pat = new byte[P];
        private readonly byte[] _pmt = new byte[P];
        private bool _hasPat, _hasPmt;
        private readonly object _headerLock = new object();

        public Action<byte[], int> ChunkWritten { get; set; }
        public string Format { get { return "mpegts"; } }

        public TsChunker(IChunkStore store)
        {
            _store = store;
        }

        public long LastKeyPts
        {
            get { return _hasLastPts ? System.Threading.Interlocked.Read(ref _lastPts) : -1; }
        }

        public byte[] Header
        {
            get
            {
                lock (_headerLock)
                {
                    if (!_hasPat || !_hasPmt) return new byte[0];
                    byte[] h = new byte[P * 2];
                    Buffer.BlockCopy(_pat, 0, h, 0, P);
                    Buffer.BlockCopy(_pmt, 0, h, P, P);
                    return h;
                }
            }
        }

        public void Feed(byte[] data, int length)
        {
            int i = 0;
            if (_pendingLen > 0)
            {
                int need = P - _pendingLen;
                int take = Math.Min(need, length);
                Buffer.BlockCopy(data, 0, _pending, _pendingLen, take);
                _pendingLen += take;
                i = take;
                if (_pendingLen < P) return;
                _pendingLen = 0;
                if (_pending[0] == 0x47) Packet(_pending, 0);
            }
            while (i < length)
            {
                if (data[i] != 0x47) { i++; continue; }   // втратили синхронізацію — шукаємо наступний 0x47
                if (length - i < P)
                {
                    _pendingLen = length - i;
                    Buffer.BlockCopy(data, i, _pending, 0, _pendingLen);
                    return;
                }
                Packet(data, i);
                i += P;
            }
        }

        private void Packet(byte[] b, int o)
        {
            int pid = ((b[o + 1] & 0x1F) << 8) | b[o + 2];
            bool pusi = (b[o + 1] & 0x40) != 0;
            int afc = (b[o + 3] >> 4) & 3;

            if (pid == 0 && pusi) ParsePat(b, o);
            else if (pid == _pmtPid && pusi) ParsePmt(b, o);

            int video = _videoPid >= 0 ? _videoPid : 0x100;
            if (pid == video && pusi && (afc & 2) != 0 && b[o + 4] > 0 && (b[o + 5] & 0x40) != 0)
            {
                // ключовий кадр (random access indicator) — початок нового шматка
                long pts = ReadPesPts(b, o);
                if (_started && _chunkLen > 0)
                {
                    _store.Add(_chunk, _chunkLen, _chunkPts);
                    Action<byte[], int> cw = ChunkWritten;
                    if (cw != null) { try { cw(_chunk, _chunkLen); } catch { } }
                }
                _chunkLen = 0;
                _chunkPts = pts;
                System.Threading.Interlocked.Exchange(ref _lastPts, pts);
                _hasLastPts = pts >= 0;
                _started = true;
            }
            if (!_started) return;
            if (pid == 0 || pid == _pmtPid) return; // заголовки додаються окремо на початок кліпу

            if (_chunkLen + P > _chunk.Length)
            {
                byte[] bigger = new byte[_chunk.Length * 2];
                Buffer.BlockCopy(_chunk, 0, bigger, 0, _chunkLen);
                _chunk = bigger;
            }
            Buffer.BlockCopy(b, o, _chunk, _chunkLen, P);
            _chunkLen += P;
        }

        /// PTS із заголовка PES на початку пакета (90 кГц) або −1.
        private static long ReadPesPts(byte[] b, int o)
        {
            int afc = (b[o + 3] >> 4) & 3;
            int p = o + 4;
            if ((afc & 2) != 0) p += 1 + b[o + 4];
            if ((afc & 1) == 0 || p + 14 > o + P) return -1;
            if (b[p] != 0 || b[p + 1] != 0 || b[p + 2] != 1) return -1;
            if ((b[p + 7] & 0x80) == 0) return -1;            // немає PTS
            int q = p + 9;
            long pts = ((long)(b[q] >> 1) & 0x07) << 30;
            pts |= (long)b[q + 1] << 22;
            pts |= (long)(b[q + 2] >> 1) << 15;
            pts |= (long)b[q + 3] << 7;
            pts |= (long)(b[q + 4] >> 1);
            return pts;
        }

        private static int PayloadStart(byte[] b, int o)
        {
            int afc = (b[o + 3] >> 4) & 3;
            int p = o + 4;
            if ((afc & 2) != 0) p += 1 + b[o + 4];
            if ((afc & 1) == 0) return -1;
            p += 1 + b[p];      // pointer_field
            return p;
        }

        private void ParsePat(byte[] b, int o)
        {
            int p = PayloadStart(b, o);
            if (p < 0 || p + 8 > o + P) return;
            int sectionLen = ((b[p + 1] & 0x0F) << 8) | b[p + 2];
            int end = Math.Min(p + 3 + sectionLen - 4, o + P);
            for (int i = p + 8; i + 4 <= end; i += 4)
            {
                int program = (b[i] << 8) | b[i + 1];
                int pid = ((b[i + 2] & 0x1F) << 8) | b[i + 3];
                if (program != 0) { _pmtPid = pid; break; }
            }
            lock (_headerLock)
            {
                Buffer.BlockCopy(b, o, _pat, 0, P);
                _hasPat = true;
            }
        }

        private void ParsePmt(byte[] b, int o)
        {
            int p = PayloadStart(b, o);
            if (p < 0 || p + 12 > o + P) return;
            int sectionLen = ((b[p + 1] & 0x0F) << 8) | b[p + 2];
            int end = Math.Min(p + 3 + sectionLen - 4, o + P);
            int infoLen = ((b[p + 10] & 0x0F) << 8) | b[p + 11];
            for (int i = p + 12 + infoLen; i + 5 <= end;)
            {
                int type = b[i];
                int pid = ((b[i + 1] & 0x1F) << 8) | b[i + 2];
                int esLen = ((b[i + 3] & 0x0F) << 8) | b[i + 4];
                if ((type == 0x1B || type == 0x24 || type == 0x51 || type == 0x02) && _videoPid < 0) _videoPid = pid;
                i += 5 + esLen;
            }
            lock (_headerLock)
            {
                Buffer.BlockCopy(b, o, _pmt, 0, P);
                _hasPmt = true;
            }
        }
    }

    // ---------------- розбір фрагментованого MP4 (для AV1) ----------------
    /// ffmpeg з -movflags frag_keyframe+empty_moov+default_base_moof: ftyp+moov, далі пари moof+mdat,
    /// кожен фрагмент починається з ключового кадру. Час фрагмента — tfdt відеодоріжки.
    internal sealed class Mp4Chunker : IStreamChunker
    {
        private readonly IChunkStore _store;
        private byte[] _buf = new byte[1 << 20];
        private int _bufLen;
        private readonly MemoryStream _header = new MemoryStream();
        private bool _headerDone;
        private byte[] _headerBytes = new byte[0];
        private readonly object _headerLock = new object();

        private readonly MemoryStream _frag = new MemoryStream();
        private long _fragPts = -1;
        private bool _hasFrag;
        private long _lastPts = -1;
        private volatile bool _hasLastPts;

        private int _videoTrack = -1;
        private long _videoTimescale = 0;

        public Action<byte[], int> ChunkWritten { get; set; }
        public string Format { get { return "mp4"; } }

        public Mp4Chunker(IChunkStore store)
        {
            _store = store;
        }

        public long LastKeyPts
        {
            get { return _hasLastPts ? System.Threading.Interlocked.Read(ref _lastPts) : -1; }
        }

        public byte[] Header
        {
            get { lock (_headerLock) return _headerBytes; }
        }

        public void Feed(byte[] data, int length)
        {
            if (_bufLen + length > _buf.Length)
            {
                byte[] bigger = new byte[Math.Max(_buf.Length * 2, _bufLen + length)];
                Buffer.BlockCopy(_buf, 0, bigger, 0, _bufLen);
                _buf = bigger;
            }
            Buffer.BlockCopy(data, 0, _buf, _bufLen, length);
            _bufLen += length;

            int pos = 0;
            while (_bufLen - pos >= 8)
            {
                long size = ReadU32(_buf, pos);
                int hdr = 8;
                if (size == 1)
                {
                    if (_bufLen - pos < 16) break;
                    size = (long)ReadU64(_buf, pos + 8);
                    hdr = 16;
                }
                if (size < hdr) { pos = _bufLen; break; }      // зламаний потік — скидаємо
                if (_bufLen - pos < size) break;                // бокс ще не прийшов повністю
                string type = Encoding.ASCII.GetString(_buf, pos + 4, 4);
                Box(type, _buf, pos, (int)size, hdr);
                pos += (int)size;
            }
            if (pos > 0)
            {
                Buffer.BlockCopy(_buf, pos, _buf, 0, _bufLen - pos);
                _bufLen -= pos;
            }
        }

        private void Box(string type, byte[] b, int pos, int size, int hdr)
        {
            if (!_headerDone)
            {
                if (type == "moof")
                {
                    _headerDone = true;
                    lock (_headerLock) _headerBytes = _header.ToArray();
                }
                else
                {
                    _header.Write(b, pos, size);
                    if (type == "moov") ParseMoov(b, pos + hdr, pos + size);
                    return;
                }
            }
            if (type == "moof")
            {
                long pts = FragmentPts(b, pos + hdr, pos + size);
                if (_hasFrag && _frag.Length > 0)
                {
                    byte[] chunk = _frag.ToArray();
                    _store.Add(chunk, chunk.Length, _fragPts);
                    Action<byte[], int> cw = ChunkWritten;
                    if (cw != null) { try { cw(chunk, chunk.Length); } catch { } }
                }
                _frag.SetLength(0);
                _fragPts = pts;
                _hasFrag = true;
                System.Threading.Interlocked.Exchange(ref _lastPts, pts);
                _hasLastPts = pts >= 0;
            }
            if (_hasFrag) _frag.Write(b, pos, size);
        }

        // ---- moov: яка доріжка відео і її timescale ----
        private void ParseMoov(byte[] b, int start, int end)
        {
            foreach (int[] trak in Children(b, start, end, "trak"))
            {
                int trackId = -1;
                long timescale = 0;
                bool video = false;
                foreach (int[] tkhd in Children(b, trak[0], trak[1], "tkhd"))
                {
                    int v = b[tkhd[0]];
                    trackId = (int)ReadU32(b, tkhd[0] + (v == 1 ? 20 : 12));
                }
                foreach (int[] mdia in Children(b, trak[0], trak[1], "mdia"))
                {
                    foreach (int[] mdhd in Children(b, mdia[0], mdia[1], "mdhd"))
                    {
                        int v = b[mdhd[0]];
                        timescale = ReadU32(b, mdhd[0] + (v == 1 ? 20 : 12));
                    }
                    foreach (int[] hdlr in Children(b, mdia[0], mdia[1], "hdlr"))
                        video = Encoding.ASCII.GetString(b, hdlr[0] + 8, 4) == "vide";
                }
                if (video && _videoTrack < 0) { _videoTrack = trackId; _videoTimescale = timescale; }
            }
        }

        // ---- moof: tfdt відеодоріжки → 90 кГц ----
        private long FragmentPts(byte[] b, int start, int end)
        {
            if (_videoTimescale <= 0) return -1;
            foreach (int[] traf in Children(b, start, end, "traf"))
            {
                int trackId = -1;
                long baseTime = -1;
                foreach (int[] tfhd in Children(b, traf[0], traf[1], "tfhd")) trackId = (int)ReadU32(b, tfhd[0] + 4);
                foreach (int[] tfdt in Children(b, traf[0], traf[1], "tfdt"))
                {
                    int v = b[tfdt[0]];
                    baseTime = v == 1 ? (long)ReadU64(b, tfdt[0] + 4) : ReadU32(b, tfdt[0] + 4);
                }
                if (trackId == _videoTrack && baseTime >= 0)
                    return (long)(baseTime * (double)Pts.Hz / _videoTimescale) & ((1L << 33) - 1);
            }
            return -1;
        }

        /// Дочірні бокси типу type у межах [start, end): масиви {початок вмісту, кінець боксу}.
        private static List<int[]> Children(byte[] b, int start, int end, string type)
        {
            List<int[]> list = new List<int[]>();
            int pos = start;
            while (pos + 8 <= end)
            {
                long size = ReadU32(b, pos);
                int hdr = 8;
                if (size == 1) { size = (long)ReadU64(b, pos + 8); hdr = 16; }
                else if (size == 0) size = end - pos;
                if (size < hdr || pos + size > end) break;
                if (Encoding.ASCII.GetString(b, pos + 4, 4) == type) list.Add(new int[] { pos + hdr, pos + (int)size });
                pos += (int)size;
            }
            return list;
        }

        private static long ReadU32(byte[] b, int o)
        {
            return ((long)b[o] << 24) | ((long)b[o + 1] << 16) | ((long)b[o + 2] << 8) | b[o + 3];
        }

        private static ulong ReadU64(byte[] b, int o)
        {
            return ((ulong)ReadU32(b, o) << 32) | (ulong)ReadU32(b, o + 4);
        }
    }
}
