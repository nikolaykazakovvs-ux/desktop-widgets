using System;
using System.Collections.Generic;

namespace DesktopWidgets.Limits.Menu
{
    public static class WidgetLayout
    {
        public const string Tabs = "tabs";
        public const string Feed = "feed";

        public static string Normalize(string layout)
        {
            return layout == Feed ? Feed : Tabs;
        }

        public static string SelectProvider(string preferredId, IEnumerable<string> visibleIds)
        {
            string first = null;
            foreach (string id in visibleIds)
            {
                if (string.IsNullOrEmpty(id)) continue;
                if (id == preferredId) return id;
                if (first == null) first = id;
            }
            return first;
        }
    }
}
