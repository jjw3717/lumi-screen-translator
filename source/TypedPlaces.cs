using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace Lumi
{
    // v6.0.4 글자를 입력하고 있는 자리를 찾는다. 입력한 글은 번역으로 덮지 않는다.
    //  루미는 글쇠를 '언제' 눌렀는지만 알고, 어디에 입력했는지는 모른다. 그래서 글쇠를 누를 때마다 글이 조금씩 늘어나는 자리를 찾는다.
    //  글쇠 하나는 한 곳에만 글을 넣는다. 함께 바뀐 다른 자리(켜진 단추, 안내 글, 남은 글자 수)는 보통 변화이므로 읽어서 번역한다.
    internal sealed class TypedPlaces
    {
        internal const int TypingHoldMs = 700; // 마지막 글자를 입력한 뒤 이 시간까지는 입력하는 중으로 본다
        private const int KeyLagMs = 150;      // 글쇠를 누른 뒤 글자가 화면에 나올 때까지 걸리는 시간
        private const int RecentMs = 1000;     // 이 안에 본 모습과 견줘 글이 늘어났는지 본다
        private const int SureKeys = 3;        // 글쇠를 세 번 보고 정한다
        private const int GiveUpKeys = 8;      // 한글은 한 글자를 여러 번에 나눠 그리므로, 늘어나는지 알 때까지 조금 더 본다
        private const int ForgetMs = 10000;
        private const int MaxPlaces = 32;
        private const int MaxHeight = 64;      // 한 번에 입력한 글은 한두 줄이다. 이보다 높은 자리는 입력한 글로 보지 않는다

        private sealed class Place
        {
            internal Rectangle Area;           // 바뀌어 있던 자리를 모두 합친 것
            internal Rectangle Cover;          // 그 위에 떠 있던 번역의 자리(고쳐 쓰는 문단)
            internal Rectangle Last;           // 마지막으로 본 바뀐 자리
            internal Rectangle Ink;            // 그 안에서 글자가 차지한 자리
            internal SmallChangeText.Shot Shot; // 바로 앞에 본 모습(글자를 입력하는 동안에만)
            internal ulong Mark;               // 그 자리 그림의 지문
            internal int Keys, KeyTick;        // 함께 바뀐 글쇠 수와 그 마지막 때
            internal int StillKeys, StillTick; // 이 자리는 그대로인데 더 눌린 글쇠 수
            internal int FirstAt, LastAt;
            internal int FirstWidth;           // 처음 나타난 글의 너비
            internal int OldWidth;             // 그 자리에 전에 있던 글의 너비
            internal bool Grew;                // 글이 조금씩 늘거나 줄었다
            internal bool Sure;                // 입력하는 자리로 정해졌다
        }

        private readonly List<Place> places = new List<Place>();

        internal bool Any { get { return places.Any(p => p.Sure); } }

        internal void Clear() { places.Clear(); }

        internal static bool IsTyping(int now, int lastTyped)
        {
            return lastTyped != 0 && unchecked((uint)(now - lastTyped)) < TypingHoldMs;
        }

        // 바뀐 조각들을 나눈다. typed = 입력한 글, wait = 아직 모르는 자리(다음 글쇠를 보고 안다). 어디에도 넣지 않은 조각은 보통 변화다.
        //  before = 견주는 예전 그림, lookBefore = 바로 앞에 화면을 본 때(0 = 모름), whole = 화면의 여러 줄이 함께 바뀌었다
        internal void Look(Bitmap before, Bitmap image, List<Rectangle> pieces, int now, int lookBefore, int lastTyped,
            List<Rectangle> typed, List<Rectangle> wait, bool whole = false)
        {
            bool typing = IsTyping(now, lastTyped);
            uint gap = lookBefore == 0 ? 0u : unchecked((uint)(now - lookBefore));
            bool known = lookBefore != 0 && gap <= TypingHoldMs;
            // 바로 앞에 본 화면 뒤에 눌린 글쇠가 있어야 그 글쇠가 바꾼 자리일 수 있다
            bool byKey = typing && unchecked(lastTyped - (known ? lookBefore : now - 2 * KeyLagMs)) > -KeyLagMs;
            int looks = known ? Math.Max(1, (int)(gap / 150)) : 2; // 늦게 보았으면 그동안 글자가 더 들어갔을 수 있다

            places.RemoveAll(p => !p.Sure && unchecked((uint)(now - p.LastAt)) > ForgetMs);
            var seen = new Place[pieces.Count];
            for (int i = 0; i < pieces.Count; i++)
            {
                Rectangle piece = pieces[i];
                // 큰 화면의 큰 글자도 받아들이고, 입력 칸이 한 줄 늘어나며 함께 바뀐 자리도 입력한 글로 본다
                int most = Math.Max(MaxHeight, image.Height / 12);
                foreach (Place q in places)
                {
                    if (!q.Sure || !q.Area.IntersectsWith(piece)) continue;
                    // 입력 칸은 한 번에 한 줄쯤 늘어난다. 그보다 높으면 입력 칸 바로 밑에 열린 제안 목록이다
                    int grown = Math.Max(MaxHeight, q.Area.Height + LetterHeight(q.Area) * 5 / 2);
                    most = byKey && piece.Width <= q.Area.Width + 160 ? grown : Math.Min(most, grown);
                }
                if (piece.Height > most) continue;
                SmallChangeText.Shot shot = SmallChangeText.Take(image, piece);
                Rectangle ink = shot.Ink;
                Place p = Find(piece, seen);
                if (p != null && p.Sure)
                {
                    // Enter 를 누르면 입력 시각이 지워지지만 바로 앞에 친 글자도 입력한 글이다. 색만 바뀐 것(마우스로 고름)도 그대로 입력한 글이다
                    bool recent = lastTyped != 0 || unchecked((uint)(now - p.LastAt)) <= TypingHoldMs;
                    bool recolored = !byKey && SmallChangeText.ShapeChanges(before, image, piece).Count == 0;
                    if (!(whole && NewText(p, piece, ink)) && (byKey || recolored || (recent && GoesOn(p, piece, ink))))
                    {
                        if (byKey) p.KeyTick = lastTyped;
                        if (!recolored && piece.Right >= p.Ink.Right - 2) p.Ink = ink.Width > 0 ? ink : new Rectangle(piece.Left, piece.Top, 0, piece.Height);
                        p.LastAt = now;
                        // 줄 전체의 색이 바뀐 것(마우스를 올린 줄)이면 그 줄의 다른 글까지 입력한 글로 보지 않는다
                        if (recolored && piece.Width > p.Area.Width + LetterHeight(p.Area) * 2) continue;
                        p.Area = Rectangle.Union(p.Area, piece);
                        seen[i] = p;
                        continue;
                    }
                    places.Remove(p); // 입력한 글이 통째로 없어지거나 다른 것으로 바뀌었다(보내기, 쪽 넘김)
                    p = null;
                }
                if (p == null)
                {
                    if (places.Count >= MaxPlaces && !DropOldest(seen)) continue;
                    p = new Place();
                    places.Add(p);
                }
                seen[i] = p;
                SmallChangeText.Shot last = unchecked((uint)(now - p.LastAt)) <= RecentMs ? p.Shot : null;
                p.LastAt = now;
                ulong mark = SmallChangeGate.Mark(image, piece);
                if (mark != p.Mark || piece != p.Last)
                {
                    SmallChangeText.Shot old = p.Keys == 0 || last == null ? SmallChangeText.Take(before, piece) : null;
                    if (p.Keys == 0) p.OldWidth = old.Ink.Width;
                    Note(p, piece, last ?? old, shot, byKey, now, lastTyped, looks);
                    p.Mark = mark;
                    p.Last = piece;
                    p.Shot = typing ? shot : null;
                }
                else if (p.Keys > 0 && lastTyped != p.StillTick)
                {
                    // 글쇠를 더 눌렀는데 이 자리는 그대로다 → 다른 곳에 입력하고 있다
                    p.StillTick = lastTyped;
                    if (++p.StillKeys >= SureKeys) p.Keys = 0;
                }
            }

            // 글쇠를 누를 때마다 조금씩 늘어난 자리가 입력하는 자리다. 입력을 멈췄으면 글자 몇 개가 생긴 자리로 본다
            Place best = places.Where(p => !p.Sure && p.Keys > 0 && !WroteElsewhere(p, now) && ((p.Keys >= SureKeys && p.Grew) || (!typing && IsFewLetters(p))))
                .OrderByDescending(p => p.Keys >= SureKeys).ThenBy(p => p.FirstWidth).ThenBy(p => p.FirstAt).FirstOrDefault();
            if (best != null)
            {
                // 표 프로그램은 입력한 글을 칸과 수식 입력줄에 함께 보여 준다. 같은 글쇠로 함께 자란 자리는 모두 입력한 글이다
                int firstAt = best.FirstAt;
                bool grew = best.Keys >= SureKeys && best.Grew;
                foreach (Place p in places.Where(p => ReferenceEquals(p, best) || (grew && !p.Sure && p.Keys >= SureKeys && p.Grew && p.FirstAt == firstAt)).ToList())
                {
                    p.Sure = true;
                    p.Shot = null;
                }
            }

            for (int i = 0; i < seen.Length; i++)
            {
                Place p = seen[i];
                if (p == null) continue;
                if (p.Sure) typed.Add(pieces[i]);
                else if (p.Keys == 0) continue;
                else if (!typing || p.Keys >= GiveUpKeys || (p.Keys >= SureKeys && p.Grew) || WroteElsewhere(p, now)) p.Keys = 0;
                else wait.Add(pieces[i]);
            }
        }

        // 채팅 입력 칸이 한 줄 늘어나면 입력한 글까지 모두 위로 밀린다. 새 자리에서도 입력한 글이다
        internal void MoveWith(Bitmap before, Bitmap now, int dy, int look)
        {
            foreach (Place p in places)
            {
                if (!p.Sure || !SmallChangeText.MovedBy(before, now, p.Area, dy)) continue;
                Rectangle to = p.Area;
                to.Offset(0, dy);
                p.Area = Rectangle.Union(p.Area, to);
                p.Ink = Rectangle.Empty;
                p.LastAt = look;
            }
        }

        // 두세 줄짜리 낮은 입력 칸은 화면이 밀린 것으로 보이지 않는다. 그런 칸이 위로 한 줄 늘어나 앞에 쓴 줄이 밀려 올라가도, 올라간 자리까지 입력한 글이다
        internal void GrowUp(Bitmap before, Bitmap now, List<Rectangle> changes, int look)
        {
            foreach (Place p in places)
            {
                if (!p.Sure) continue;
                int top = p.Area.Top;
                foreach (Rectangle change in changes) if (change.IntersectsWith(p.Area)) top = Math.Min(top, change.Top);
                // 줄 끝의 낱말은 다음 줄로 넘어가므로 왼쪽 반만 견준다
                var start = new Rectangle(p.Area.X, p.Area.Y, p.Area.Width / 2, p.Area.Height);
                int up = SmallChangeText.MovedUp(before, now, start, Math.Min(120, p.Area.Top - top + 6));
                if (up == 0) continue;
                p.Area = Rectangle.FromLTRB(p.Area.Left, p.Area.Top - up, p.Area.Right, p.Area.Bottom);
                p.Ink = Rectangle.Empty;
                p.LastAt = look;
            }
        }

        // 입력한 글을 덮고 있는 번역이 있는가. 그 번역이 놓인 자리 전체를 기억해, 고쳐 쓰는 문단이 통째로 보이게 한다
        internal bool Uncover(List<TextPatch> shown, Bitmap image = null)
        {
            if (shown == null) return false;
            bool any = false;
            foreach (Place p in places)
                foreach (TextPatch patch in shown)
                {
                    // 바로 앞 낱말 뒤에 이어서 쓰고 있어도 그 번역을 걷는다(번역이 원문보다 길면 새 글자를 덮는다)
                    //  번역은 오른쪽으로만 길어진다. 그 글의 낱말 사이만큼, 또는 번역이 원문보다 긴 만큼만 더 본다(입력 칸 앞의 이름표는 그대로 둔다)
                    int line = patch.Area.Height / Math.Max(1, patch.LineCount);
                    int longer = patch.LineCount > 1 ? 0 : patch.Text.Sum(c => c > 0x2E80 ? 7 : 4) * line / 10 - patch.Area.Width;
                    var near = new Rectangle(patch.Area.X, patch.Area.Y, patch.Area.Width + Math.Max(Math.Max(3, line / 4), longer), patch.Area.Height);
                    if (!p.Sure || (!TextFilters.SharesTextArea(near, p.Area) && !GoesOnBehind(image, patch.Area, line, p.Area))) continue;
                    p.Cover = p.Cover.IsEmpty ? patch.Area : Rectangle.Union(p.Cover, patch.Area);
                    any = true;
                }
            return any;
        }

        // 새 글이 앞 글의 낱말 사이만큼만 떨어져 있으면 그 글에 이어 쓴 것이다
        private static bool GoesOnBehind(Bitmap image, Rectangle text, int line, Rectangle typed)
        {
            if (image == null || typed.X < text.Right || typed.X - text.Right > line) return false;
            Rectangle row = Rectangle.FromLTRB(text.Left, Math.Max(text.Top, typed.Top), text.Right, Math.Min(text.Bottom, typed.Bottom));
            if (row.Height * 2 < Math.Min(text.Height, typed.Height)) return false;
            int end, gap = Math.Min(line, SmallChangeText.WordGap(image, row, out end));
            return typed.X - end <= gap * 5 / 4;
        }

        // 번역으로 덮지 않을 자리들
        internal List<Rectangle> Areas()
        {
            return places.Where(p => p.Sure).Select(p => p.Cover.IsEmpty ? p.Area : Rectangle.Union(p.Area, p.Cover)).ToList();
        }

        // 그 가운데 before 에서 now 로 바뀌는 사이 다른 글로 바뀌지 않은 자리들. 바뀐 자리에는 새 글이 왔으므로 번역한다
        internal List<Rectangle> StillThere(Bitmap before, Bitmap now)
        {
            return places.Where(p => p.Sure && !Replaced(p, before, now, 0)).Select(p => p.Cover.IsEmpty ? p.Area : Rectangle.Union(p.Area, p.Cover)).ToList();
        }

        // 견줄 그림이 before 에서 now 로 바뀐다. 다른 글로 바뀐 자리는 잊는다
        internal void DropReplaced(Bitmap before, Bitmap now, int look)
        {
            places.RemoveAll(p => p.Sure && Replaced(p, before, now, look));
        }

        // look = 지금 화면을 살핀 때(0 = 살피지 않음). 방금 살펴본 자리는 이미 정해졌다. 글자 몇 개와 깜빡이는 글자 막대는 봐준다
        private static bool Replaced(Place p, Bitmap before, Bitmap now, int look)
        {
            if (look != 0 && p.LastAt == look) return false;
            return SmallChangeText.StrongPixels(before, now, p.Area) > Math.Max(p.Area.Height * 6, p.Area.Width * p.Area.Height / 50);
        }

        // 한 자리가 old 에서 shot 으로 바뀌었다. 글쇠 하나로 할 수 있는 만큼(글자 몇 개)만 바뀌었는지 보고 적어 둔다.
        //  한꺼번에 나타나거나 통째로 바뀐 글은 입력한 글이 아니다(안내 글, 자막, 글쇠로 넘긴 쪽). 지켜보지 않고 바로 읽게 한다
        private static void Note(Place p, Rectangle piece, SmallChangeText.Shot old, SmallChangeText.Shot shot, bool byKey, int now, int lastTyped, int looks)
        {
            p.StillKeys = 0;
            p.StillTick = lastTyped;
            Rectangle was = old.Ink, ink = shot.Ink;
            p.Ink = ink;
            int h = LetterHeight(ink), few = h * (2 + looks);
            bool letters = ink.Width <= few; // 글자 몇 개만 있다(빈 칸이나 안내 글이 있던 칸의 첫 글자)
            bool edited = was.Width > 0 && Math.Abs(ink.Width - was.Width) <= few && // 있던 글에서 글자 몇 개가 늘거나 줄었다
                SmallChangeText.SameColumns(old, shot) >= Math.Min(ink.Width, was.Width) - h * 2 * looks;
            if (!byKey || (!letters && !edited))
            {
                p.Keys = 0;
                p.Area = piece;
            }
            else if (p.Keys == 0 || !edited)
            {
                p.Keys = 1;
                p.KeyTick = lastTyped;
                p.FirstAt = now;
                p.FirstWidth = ink.Width;
                p.Grew = false;
                p.Area = piece;
            }
            else
            {
                if (p.KeyTick != lastTyped) { p.Keys++; p.KeyTick = lastTyped; }
                if (Math.Abs(ink.Right - was.Right) >= 3 || Math.Abs(ink.Left - was.Left) >= 3) p.Grew = true;
                p.Area = Rectangle.Union(p.Area, piece);
            }
        }

        private static int LetterHeight(Rectangle ink) { return Math.Min(40, Math.Max(12, ink.Height)); }

        // 빈 자리에 글자 몇 개가 새로 생겼거나, 안내 글이 글자 몇 개로 바뀌었는가. 켜짐이 꺼짐으로 바뀐 것처럼 비슷한 너비의 글이 있던 자리는 아니다
        private static bool IsFewLetters(Place p)
        {
            return p.Ink.Width > 0 && p.Ink.Width <= LetterHeight(p.Ink) * 3 * p.Keys &&
                (p.OldWidth * 2 < p.Ink.Width || p.OldWidth > p.Ink.Width * 2);
        }

        // 쉬었다가 누른 첫 글쇠는 세지 않는다(단축키일 수 있어서). 글자 하나만큼 바뀌었거나, 앞부분은 그대로이고 줄 끝이 조금만 움직였으면 이어서 입력한 것이다.
        //  앞부분부터 바뀌었으면 입력한 글이 지워지고 안내 글이 돌아온 것이다(보내기 단추)
        private static bool GoesOn(Place p, Rectangle piece, Rectangle ink)
        {
            int h = LetterHeight(p.Area);
            return piece.Width <= h * 2 || (piece.Left > p.Area.Left + h && ink.Width > 0 && Math.Abs(ink.Right - p.Ink.Right) <= h * 3);
        }

        // 글쇠를 누른 직후에 쪽이 넘어가, 입력한 글이 있던 자리에 너비가 다른 글이 첫 글자부터 새로 왔는가
        private static bool NewText(Place p, Rectangle piece, Rectangle ink)
        {
            int h = LetterHeight(p.Area);
            return ink.Width > h * 4 && Math.Abs(ink.Width - p.Area.Width) > h * 4 && piece.Left <= p.Area.Left + h && piece.Contains(p.Ink);
        }

        // 이 자리를 바꾼 글쇠가 이미 정해진 다른 자리에 글을 넣었는가
        private bool WroteElsewhere(Place p, int now)
        {
            return places.Any(s => s.Sure && !ReferenceEquals(s, p) && unchecked(s.KeyTick - p.KeyTick) >= 0 && unchecked((uint)(now - s.KeyTick)) < TypingHoldMs);
        }

        private bool DropOldest(Place[] taken)
        {
            Place old = places.Where(p => !p.Sure && Array.IndexOf(taken, p) < 0).OrderBy(p => p.LastAt).FirstOrDefault() ??
                places.Where(p => Array.IndexOf(taken, p) < 0).OrderBy(p => p.LastAt).FirstOrDefault();
            return old != null && places.Remove(old);
        }

        private Place Find(Rectangle piece, Place[] taken)
        {
            Place best = null;
            double bestShare = 0;
            foreach (Place p in places)
            {
                if (!p.Sure && Array.IndexOf(taken, p) >= 0) continue;
                Rectangle both = Rectangle.Intersect(p.Area, piece);
                double common = both.Width > 0 && both.Height > 0 ? (double)both.Width * both.Height : 0;
                double share = common / ((double)p.Area.Width * p.Area.Height + (double)piece.Width * piece.Height - common);
                if (p.Sure || p.Keys > 0)
                {
                    // 다음 글자는 앞 글자 바로 옆에 생긴다
                    int rows = Math.Min(p.Area.Bottom, piece.Bottom) - Math.Max(p.Area.Top, piece.Top);
                    int away = Math.Max(piece.Left - p.Area.Right, p.Area.Left - piece.Right);
                    if (rows * 2 < Math.Min(p.Area.Height, piece.Height) || away > Math.Max(16, Math.Min(p.Area.Height, 40))) continue;
                    share += p.Sure ? 2 : 1;
                }
                else if (share < 0.3) continue;
                if (share > bestShare) { bestShare = share; best = p; }
            }
            return best;
        }
    }
}
