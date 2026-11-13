using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace MyLaunchpad.Core
{
    public enum ItemType
    {
        App,       // .exe
        Shortcut,  // .lnk (target resolved at import time, original .lnk kept as fallback)
        Uwp,       // shell:AppsFolder parsing name (AppUserModelID for packaged apps)
        Url,       // web address
        Path,      // folder or any other file opened with its default handler
        Folder     // a group inside the launcher
    }

    public sealed class LaunchItem
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public ItemType Type { get; set; }
        public string Name { get; set; } = "";
        public string Target { get; set; } = "";
        public string Args { get; set; } = "";
        public string WorkingDir { get; set; } = "";
        public bool RunAsAdmin { get; set; }
        /// <summary>Original .lnk path for Shortcut items.</summary>
        public string? SourceLink { get; set; }
        /// <summary>Icon file name relative to the icons folder.</summary>
        public string? Icon { get; set; }
        /// <summary>Children, only for Folder items.</summary>
        public List<LaunchItem>? Items { get; set; }

        [JsonIgnore] public bool IsFolder => Type == ItemType.Folder;

        public LaunchItem CloneWithNewId()
        {
            return new LaunchItem
            {
                Type = Type, Name = Name, Target = Target, Args = Args, WorkingDir = WorkingDir,
                RunAsAdmin = RunAsAdmin, SourceLink = SourceLink, Icon = Icon,
                Items = Items?.Select(i => i.CloneWithNewId()).ToList()
            };
        }
    }

    public sealed class Page
    {
        public List<LaunchItem> Items { get; set; } = new();
    }

    public sealed class Settings
    {
        public string Hotkey { get; set; } = "Alt+Space";
        public int IconSize { get; set; } = 72;
        /// <summary>0 = automatic.</summary>
        public int Columns { get; set; } = 0;
        /// <summary>0 = automatic.</summary>
        public int Rows { get; set; } = 0;
        public int Blur { get; set; } = 30;
        public bool StartWithWindows { get; set; } = false;
    }

    public sealed class Config
    {
        public int Version { get; set; } = 1;
        public Settings Settings { get; set; } = new();
        public List<Page> Pages { get; set; } = new() { new Page() };

        public IEnumerable<LaunchItem> AllTopLevel() => Pages.SelectMany(p => p.Items);

        public IEnumerable<LaunchItem> AllLaunchable()
        {
            foreach (var it in AllTopLevel())
            {
                if (it.IsFolder) { foreach (var c in it.Items ?? new()) yield return c; }
                else yield return it;
            }
        }

        public IEnumerable<LaunchItem> Everything()
        {
            foreach (var it in AllTopLevel())
            {
                yield return it;
                if (it.IsFolder) foreach (var c in it.Items ?? new()) yield return c;
            }
        }

        /// <summary>Finds an item and the list that owns it (a page list or a folder's list).</summary>
        public (List<LaunchItem> owner, LaunchItem? folder)? Locate(string id)
        {
            foreach (var p in Pages)
            {
                foreach (var it in p.Items)
                {
                    if (it.Id == id) return (p.Items, null);
                    if (it.IsFolder && it.Items != null && it.Items.Any(c => c.Id == id)) return (it.Items, it);
                }
            }
            return null;
        }

        public LaunchItem? Find(string id) => Everything().FirstOrDefault(i => i.Id == id);

        /// <summary>
        /// Keeps every page within capacity (overflow moves to the next page),
        /// drops empty pages (keeps at least one) and dissolves folders with fewer than two items.
        /// </summary>
        public void Normalize(int capacity)
        {
            if (capacity < 1) capacity = 1;
            foreach (var p in Pages)
            {
                for (int i = 0; i < p.Items.Count; i++)
                {
                    var it = p.Items[i];
                    if (!it.IsFolder) continue;
                    it.Items ??= new();
                    if (it.Items.Count == 0) { p.Items.RemoveAt(i); i--; }
                    else if (it.Items.Count == 1) { p.Items[i] = it.Items[0]; }
                }
            }
            for (int i = 0; i < Pages.Count; i++)
            {
                var p = Pages[i];
                if (p.Items.Count > capacity)
                {
                    var overflow = p.Items.Skip(capacity).ToList();
                    p.Items.RemoveRange(capacity, overflow.Count);
                    if (i + 1 >= Pages.Count) Pages.Add(new Page());
                    Pages[i + 1].Items.InsertRange(0, overflow);
                }
            }
            Pages.RemoveAll(p => p.Items.Count == 0);
            if (Pages.Count == 0) Pages.Add(new Page());
        }
    }
}
