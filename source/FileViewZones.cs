using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;

namespace Lumi
{
    // v5.3.33 폴더 창(탐색기)·파일 열기/저장 창·바탕화면에서 폴더·파일 이름이 보이는 자리를 찾는다.
    // 이 자리의 글자는 번역하지 않는다(파일 이름을 어설프게 번역하면 오히려 알아보기 어려움).
    //  - 파일 목록: SHELLDLL_DefView
    //  - 왼쪽 폴더 나무: NamespaceTreeControl 안의 SysTreeView32
    //  - 탐색기(CabinetWClass) 위쪽 머리(탭·주소창·명령 막대): Microsoft.UI.Content.DesktopChildSiteBridge
    //  - 파일 대화상자(#32770)의 주소창·검색칸·파일 이름 칸·파일 형식 칸
    internal static class FileViewZones
    {
        private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc proc, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

        private static readonly HashSet<string> DialogNameClasses = new HashSet<string>(StringComparer.Ordinal)
        {
            "Address Band Root", "Breadcrumb Parent", "UniversalSearchBand", "SearchEditBoxWrapperClass",
            "ComboBoxEx32", "ComboBox", "Edit"
        };

        internal static string ClassOf(IntPtr hwnd)
        {
            var sb = new StringBuilder(128);
            return GetClassName(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : "";
        }

        // 화면 좌표의 '번역하지 않을 자리' 목록. 폴더 창이 아니면 빈 목록.
        internal static List<Rectangle> FindScreenZones(IntPtr root)
        {
            var zones = new List<Rectangle>();
            if (root == IntPtr.Zero) return zones;
            string rootClass = ClassOf(root);
            var kids = new List<KeyValuePair<IntPtr, string>>();
            bool hasShellView = false;
            try
            {
                EnumChildWindows(root, delegate(IntPtr h, IntPtr l)
                {
                    if (!IsWindowVisible(h)) return true;
                    string c = ClassOf(h);
                    if (c == "SHELLDLL_DefView") hasShellView = true;
                    kids.Add(new KeyValuePair<IntPtr, string>(h, c));
                    return kids.Count < 4000;
                }, IntPtr.Zero);
            }
            catch { return zones; }

            bool isExplorer = rootClass == "CabinetWClass" || rootClass == "ExploreWClass";
            if (!hasShellView && !isExplorer) return zones;
            bool isFileDialog = rootClass == "#32770" && hasShellView;

            foreach (var kv in kids)
            {
                string c = kv.Value;
                bool take = c == "SHELLDLL_DefView";
                if (!take && c == "SysTreeView32" && ClassOf(GetParent(kv.Key)) == "NamespaceTreeControl") take = true;
                if (!take && isExplorer && c == "Microsoft.UI.Content.DesktopChildSiteBridge") take = true;
                if (!take && isFileDialog && DialogNameClasses.Contains(c)) take = true;
                if (!take) continue;
                RECT r;
                if (!GetWindowRect(kv.Key, out r)) continue;
                var rect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                if (rect.Width < 8 || rect.Height < 8) continue;
                zones.Add(rect);
            }
            return zones;
        }

        // 그림(캡처한 영역) 좌표로 바꾼다. origin = 그림 왼쪽 위의 화면 좌표.
        internal static List<Rectangle> ToImage(List<Rectangle> screenZones, Point origin, Size imageSize)
        {
            var list = new List<Rectangle>();
            if (screenZones == null) return list;
            var imageRect = new Rectangle(Point.Empty, imageSize);
            foreach (Rectangle z in screenZones)
            {
                var r = new Rectangle(z.X - origin.X, z.Y - origin.Y, z.Width, z.Height);
                r.Intersect(imageRect);
                if (r.Width > 0 && r.Height > 0) list.Add(r);
            }
            return list;
        }

        // 글자 상자의 가운데가 '번역하지 않을 자리' 안에 있으면 참
        internal static bool Covers(List<Rectangle> zones, Rectangle area)
        {
            if (zones == null || zones.Count == 0) return false;
            var center = new Point(area.Left + area.Width / 2, area.Top + area.Height / 2);
            foreach (Rectangle z in zones) if (z.Contains(center)) return true;
            return false;
        }
    }
}
