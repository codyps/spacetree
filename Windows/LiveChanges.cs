using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;

namespace SpaceTree
{
    // One session per completed scan. Notifications are hints: read the final
    // state after a burst so a rename, replace or cross-folder move need not
    // arrive as a particular sequence of Windows events.
    internal sealed class LiveChanges : IDisposable
    {
        readonly Entry root;
        readonly Dictionary<long, Entry> index = new Dictionary<long, Entry>();
        readonly Dictionary<long, List<Entry>> aliases = new Dictionary<long, List<Entry>>();
        readonly HashSet<string> pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly CancellationTokenSource stop = new CancellationTokenSource();
        readonly FileSystemWatcher watcher;
        public volatile string Warning;
        public long Links { get; private set; }

        public LiveChanges(Entry root, CancellationToken token)
        {
            this.root = root;
            try
            {
                watcher = new FileSystemWatcher(root.FullPath) {
                    IncludeSubdirectories = true, InternalBufferSize = 65536,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size
                };
                watcher.Created += (s, e) => Queue(e.Name);
                watcher.Deleted += (s, e) => Queue(e.Name);
                watcher.Changed += (s, e) => Queue(e.Name);
                watcher.Renamed += (s, e) => { Queue(e.OldName); Queue(e.Name); };
                watcher.Error += (s, e) => Warning = "Windows missed changes. Scan again to reconcile.";
                watcher.EnableRaisingEvents = true;
                foreach (var item in Subtree(root))
                {
                    token.ThrowIfCancellationRequested();
                    if (item != root) Register(item, true);
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            stop.Cancel();
            if (watcher != null) watcher.Dispose();
        }

        void Queue(string name)
        {
            if (String.IsNullOrEmpty(name)) return;
            lock (pending)
            {
                // Retain the final spelling for case-only renames.
                pending.Remove(name);
                pending.Add(name);
            }
        }

        public string[] TakeChanges()
        {
            lock (pending)
            {
                if (pending.Count == 0) return null;
                var batch = pending.ToArray();
                pending.Clear();
                return batch;
            }
        }

        static IEnumerable<Entry> Subtree(Entry first)
        {
            var stack = new Stack<Entry>();
            stack.Push(first);
            while (stack.Count > 0)
            {
                var item = stack.Pop();
                yield return item;
                if (item.Children != null)
                    foreach (var child in item.Children) stack.Push(child);
            }
        }

        // The first in-scope name owns the allocation. If it disappears,
        // transfer its bytes to a surviving link, including across folders.
        void Register(Entry item, bool initial)
        {
            if (item.Id == 0 || item.Id == -1) return;
            Entry owner;
            if (!index.TryGetValue(item.Id, out owner))
            {
                index.Add(item.Id, item);
                return;
            }
            if (item.Children != null) return;
            List<Entry> others;
            if (!aliases.TryGetValue(item.Id, out others))
                aliases[item.Id] = others = new List<Entry>();
            if (item.Note == null && owner.Note != null)
            {
                index[item.Id] = item;
                others.Add(owner);
            }
            else
            {
                if (!initial && item.Allocated != 0)
                {
                    item.Parent.Adjust(0, 0, -item.Allocated);
                    item.Allocated = 0;
                }
                item.Note = "Hard link · allocation counted elsewhere";
                others.Add(item);
            }
            Links++;
        }

        void Unregister(Entry item)
        {
            Entry owner;
            if (!index.TryGetValue(item.Id, out owner)) return;
            List<Entry> others;
            if (!aliases.TryGetValue(item.Id, out others))
            {
                if (owner == item) index.Remove(item.Id);
                return;
            }
            if (owner == item)
            {
                var next = others[others.Count - 1];
                others.RemoveAt(others.Count - 1);
                next.Note = null;
                next.Allocated = item.Allocated;
                // A simultaneous move may have detached the surviving name.
                // Its allocation will be included when it is attached again.
                if (next.Parent != null) next.Parent.Adjust(0, 0, next.Allocated);
                item.Parent.Adjust(0, 0, -item.Allocated);
                item.Allocated = 0;
                index[item.Id] = next;
            }
            else others.Remove(item);
            Links--;
            if (others.Count == 0) aliases.Remove(item.Id);
        }

        internal sealed class Change
        {
            public Entry Old, Fresh, Moved;
        }

        // Only this worker reads disk. The UI keeps using the old tree until
        // the entire batch is ready. No worker mutates a displayed Entry.
        public List<Change> Read(string[] paths)
        {
            var changes = new List<Change>();
            var destinations = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            var token = stop.Token;
            foreach (string relative in paths.OrderBy(p => p.Length))
            {
                token.ThrowIfCancellationRequested();
                string[] parts = relative.Split('\\');
                Entry parent = root;
                string key = "";
                for (int i = 0; i < parts.Length && parent != null; i++)
                {
                    string name = parts[i];
                    if (name.Length == 0 || name == "." || name == ".." || name.IndexOf(':') >= 0) break;
                    key = key.Length == 0 ? name : key + "\\" + name;
                    Entry known;
                    if (destinations.TryGetValue(key, out known)) { parent = known; continue; }
                    Entry old = parent.Children.Find(e => String.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (i < parts.Length - 1 && old != null)
                    {
                        parent = old.Children == null ? null : old;
                        continue;
                    }
                    try
                    {
                        string path = Path.Combine(root.FullPath, key);
                        Entry fresh = Scanner.ReadEntry(path, parent);
                        if (fresh == null && old == null) { destinations[key] = null; break; }
                        if (fresh != null && old != null && old.Id == fresh.Id && old.Name == fresh.Name &&
                            (old.Children == null) == (fresh.Children == null) &&
                            (old.Children != null || (old.Logical == fresh.Logical &&
                            (old.Note != null || old.Allocated == fresh.Allocated))))
                        {
                            parent = old.Children == null ? null : old;
                            continue;
                        }
                        var change = new Change { Old = old, Fresh = fresh };
                        parent = null;
                        if (fresh != null && fresh.Children != null)
                        {
                            Entry existing;
                            if (index.TryGetValue(fresh.Id, out existing) && existing.Children != null)
                            {
                                change.Moved = existing;
                                parent = existing;
                            }
                            else
                            {
                                // An incoming directory has no cached subtree. Only
                                // enumerate this branch, never the drive root.
                                var subtree = new Scanner().Scan(path, token);
                                subtree.Name = fresh.Name;
                                subtree.Parent = fresh.Parent;
                                subtree.Id = fresh.Id;
                                change.Fresh = subtree;
                            }
                        }
                        destinations[key] = parent;
                        changes.Add(change);
                    }
                    catch (Exception ex)
                    {
                        if (!(ex is IOException || ex is UnauthorizedAccessException || ex is Win32Exception)) throw;
                        Warning = "Some changed paths could not be read.";
                        break;
                    }
                }
            }
            // Windows can report a file move as independent remove/add events.
            // Reuse the exact removed name, even when other hard links exist.
            var removed = new Dictionary<long, Stack<Entry>>();
            foreach (var change in changes)
            {
                var old = change.Old;
                if (old == null || old.Children != null || old.Id == 0 || old.Id == -1) continue;
                Stack<Entry> names;
                if (!removed.TryGetValue(old.Id, out names)) removed[old.Id] = names = new Stack<Entry>();
                names.Push(old);
            }
            foreach (var change in changes)
            {
                var fresh = change.Fresh;
                Stack<Entry> names;
                if (fresh == null || fresh.Children != null || !removed.TryGetValue(fresh.Id, out names)
                    || names.Count == 0) continue;
                var old = names.Pop();
                if (old.Logical == fresh.Logical && (old.Note != null || old.Allocated == fresh.Allocated))
                    change.Moved = old;
            }
            return changes;
        }

        static void Detach(Entry item)
        {
            item.Parent.Children.Remove(item);
            item.Parent.Adjust(-item.Files, -item.Logical, -item.Allocated);
            item.Parent = null;
        }

        public void Apply(List<Change> changes)
        {
            // Detach moves first so deleting an old parent cannot discard a
            // directory moved out of it during the same batch.
            foreach (var change in changes)
                if (change.Moved != null && change.Moved.Parent != null) Detach(change.Moved);

            foreach (var change in changes)
            {
                var old = change.Old;
                if (old == null || old.Parent == null) continue;
                foreach (var entry in Subtree(old)) Unregister(entry);
                Detach(old);
            }
            foreach (var change in changes)
            {
                if (change.Fresh == null) continue;
                var item = change.Moved ?? change.Fresh;
                var parent = change.Fresh.Parent;
                if (item.Children != null && (parent.IsWithin(item) || item.Parent != null && change.Moved != null))
                {
                    Warning = "Folder changed again during update. Scan again to reconcile.";
                    continue;
                }
                item.Name = change.Fresh.Name;
                item.Parent = parent;
                parent.Children.Add(item);
                parent.Adjust(item.Files, item.Logical, item.Allocated);
                if (change.Moved == null)
                    foreach (var entry in Subtree(item)) Register(entry, false);
            }
        }
    }
}
