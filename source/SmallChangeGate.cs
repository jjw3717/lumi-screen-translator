using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;

namespace Lumi
{
    // v6.0.4 멈춘 화면의 작은 변화(글자 모양이 바뀐 자리가 화면의 1.5% 미만)를 언제 읽을지 정한다.
    //  예전에는 작은 변화를 끝까지 무시했다. 그래서 한 줄만 바뀐 화면에는 옛 번역이 그대로 남았다.
    //  이제는 바뀐 자리가 잠깐 그대로 있으면 그 자리의 글을 읽어 보고, 글이 정말 바뀌었을 때만 번역을 고친다.
    //   - 멈춘 변화: 0.3초 그대로면 읽는다. 읽어도 번역이 그대로면 다음에는 두 배 기다린다(1.2초까지).
    //   - 계속 움직이는 자리(돌아가는 표시, 초 단위 시계): 네 배 기다린 뒤 한 번 읽는다(1.2초에서 19.2초까지 늘어남).
    //   - 10초 동안 바뀌지 않은 자리는 잊고 처음부터 다시 센다.
    internal sealed class SmallChangeGate
    {
        internal const int FirstWaitMs = 300;
        internal const int StillWaitMaxMs = 1200;
        internal const int MaxWaitMs = 4800;
        private const int ForgetMs = 10000;
        private const int MaxZones = 48;

        private sealed class Zone
        {
            internal Rectangle Area;
            internal ulong Mark;       // 그 자리 그림의 지문
            internal int SeenAt;       // 이번 변화를 처음 본 때
            internal int StillSince;   // 지금 모습으로 멈춘 때
            internal int LastAt;       // 마지막으로 바뀌어 있던 때
            internal int Wait = FirstWaitMs;
            internal bool Open;        // 아직 읽지 않은 변화가 있음
        }

        private readonly List<Zone> zones = new List<Zone>();

        // 지금 읽을 때인가. bands = 예전 화면과 달라진 자리, waiting = 입력하는 글일 수 있어 지켜보는 자리(시간만 재고 읽지는 않는다)
        internal bool Due(Bitmap image, List<Rectangle> bands, int now, List<Rectangle> waiting = null)
        {
            zones.RemoveAll(z => unchecked(now - z.LastAt) > ForgetMs);
            bool due = false;
            int count = bands.Count + (waiting == null ? 0 : waiting.Count);
            var seen = new List<Zone>(count);
            for (int i = 0; i < count; i++)
            {
                Rectangle band = i < bands.Count ? bands[i] : waiting[i - bands.Count];
                ulong mark = Mark(image, band);
                Zone z = Find(band, seen);
                if (z == null)
                {
                    if (zones.Count >= MaxZones) zones.RemoveAt(0);
                    z = new Zone();
                    zones.Add(z);
                }
                seen.Add(z);
                if (!z.Open)
                {
                    z.Open = true;
                    z.SeenAt = now;
                    z.StillSince = now;
                }
                else if (z.Mark != mark || z.Area != band) z.StillSince = now;
                z.Mark = mark;
                z.Area = band;
                z.LastAt = now;
                if (i < bands.Count && (unchecked(now - z.StillSince) >= Math.Min(z.Wait, StillWaitMaxMs) ||
                    unchecked(now - z.SeenAt) >= z.Wait * 4))
                    due = true;
            }
            // 읽기 전에 원래 모습으로 돌아간 자리
            for (int i = 0; i < zones.Count; i++)
                if (!seen.Contains(zones[i])) zones[i].Open = false;
            return due;
        }

        // 바뀐 자리를 모두 읽었다. changed = 화면에 띄운 번역이 달라졌는가
        internal void MarkRead(bool changed)
        {
            for (int i = 0; i < zones.Count; i++)
            {
                Zone z = zones[i];
                if (!z.Open) continue;
                z.Open = false;
                z.Wait = changed ? FirstWaitMs : Math.Min(MaxWaitMs, z.Wait * 2);
            }
        }

        // 화면이 예전 모습과 똑같아졌다
        internal void Settle()
        {
            for (int i = 0; i < zones.Count; i++) zones[i].Open = false;
        }

        internal void Clear() { zones.Clear(); }

        // 같은 자리로 볼 구역: 겹친 넓이가 둘을 합친 넓이의 30% 이상인 것 가운데 가장 많이 겹친 것
        private Zone Find(Rectangle band, List<Zone> taken)
        {
            Zone best = null;
            double bestShare = 0.3;
            for (int i = 0; i < zones.Count; i++)
            {
                Zone z = zones[i];
                if (taken.Contains(z)) continue;
                Rectangle both = Rectangle.Intersect(z.Area, band);
                if (both.Width <= 0 || both.Height <= 0) continue;
                double common = (double)both.Width * both.Height;
                double all = (double)z.Area.Width * z.Area.Height + (double)band.Width * band.Height - common;
                double share = all <= 0 ? 0 : common / all;
                if (share >= bestShare) { bestShare = share; best = z; }
            }
            return best;
        }

        internal static unsafe ulong Mark(Bitmap image, Rectangle band)
        {
            Rectangle area = Rectangle.Intersect(new Rectangle(Point.Empty, image.Size), band);
            if (area.Width <= 0 || area.Height <= 0) return 0UL;
            BitmapData data = image.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                ulong hash = 14695981039346656037UL;
                for (int y = 0; y < area.Height; y++)
                {
                    uint* row = (uint*)((byte*)data.Scan0 + y * data.Stride);
                    for (int x = 0; x < area.Width; x++)
                    {
                        hash ^= row[x] & 0x00ffffffu;
                        hash *= 1099511628211UL;
                    }
                }
                return hash;
            }
            finally { image.UnlockBits(data); }
        }
    }
}
