// A list of refs as a tree, the sidebar's way to show `backup/one`: their names split at "/", every leading component
// a folder row with the rest nested one step under it, as a file tree's folders. Ported from RefTree.swift at fa39b0c,
// built without recursion and with at most RefTree.MaxDepth folder levels, since ref names come from the repo.
namespace Histq.Core;

/// <summary>A row of <see cref="RefTree.Rows"/>: a <see cref="Folder"/> or a <see cref="Leaf"/> ref.</summary>
/// <param name="Name">The last component of the folder's path or the ref's name (<c>one</c> of <c>backup/one</c>).</param>
/// <param name="Depth">How many folders the row is nested in.</param>
/// <param name="Id">A ref's full name; a folder's path with a trailing "/", which no ref name has.</param>
public abstract record RefTreeRow<TRef>(string Name, int Depth, string Id)
{
    /// <summary>A folder, by its path from the list's root (<c>backup</c>, <c>feature/ui</c>).</summary>
    /// <param name="Count">The refs under it, in its own folders too (collapsed ones included).</param>
    public sealed record Folder(string Path, string Name, int Depth, int Count)
        : RefTreeRow<TRef>(Name, Depth, Path + "/");

    /// <summary>A ref.</summary>
    public sealed record Leaf(TRef Ref, string Name, int Depth, string Id) : RefTreeRow<TRef>(Name, Depth, Id);
}

/// <summary>Builds the sidebar's folder tree of slash-named refs.</summary>
public static class RefTree
{
    /// <summary>
    /// The most folders a ref is nested in: a name with more components keeps the rest, joined by "/", as its row's
    /// name. A crafted ref with thousands of components (git allows it) then costs no more than this many levels.
    /// </summary>
    public const int MaxDepth = 32;

    /// <summary>
    /// <paramref name="refs"/> as rows: a name with a "/" goes under a folder row for its first component, recursively
    /// (empty components are skipped, at most <see cref="MaxDepth"/> levels). Each folder sits where its first ref is,
    /// so every level keeps the list's order. A folder for which <paramref name="isCollapsed"/> (by its path) is true
    /// lists none of its rows. Linear in the refs' name lengths.
    /// </summary>
    public static IReadOnlyList<RefTreeRow<TRef>> Rows<TRef>(
        IEnumerable<TRef> refs, Func<TRef, string> name, Func<string, bool>? isCollapsed = null)
    {
        // One pass: each ref is put in its folder, the folders made on first use, in the order they first appear.
        var root = new Node<TRef>("", "", -1);
        foreach (TRef item in refs)
        {
            string full = name(item);
            string[] components = full.Split('/', StringSplitOptions.RemoveEmptyEntries);
            // A name of no components (empty, only slashes) is a leaf at the top, named in full.
            int folders = Math.Clamp(components.Length - 1, 0, MaxDepth);
            Node<TRef> node = root;
            for (int level = 0; level < folders; level++)
            {
                node.Count++;
                node = node.Child(components[level]);
            }

            node.Count++;
            string leafName = components.Length == 0 ? full
                : components.Length - 1 > MaxDepth ? string.Join('/', components, MaxDepth, components.Length - MaxDepth)
                : components[^1];
            node.Entries.Add(new RefTreeRow<TRef>.Leaf(item, leafName, folders, full));
        }

        // Depth first with an explicit stack: a folder's row, then its entries unless it is collapsed.
        var rows = new List<RefTreeRow<TRef>>();
        var stack = new Stack<(Node<TRef> Node, int Next)>();
        stack.Push((root, 0));
        while (stack.TryPop(out (Node<TRef> Node, int Next) top))
        {
            if (top.Next >= top.Node.Entries.Count)
                continue;
            stack.Push((top.Node, top.Next + 1));
            switch (top.Node.Entries[top.Next])
            {
                case RefTreeRow<TRef> leaf:
                    rows.Add(leaf);
                    break;
                case Node<TRef> folder:
                    rows.Add(new RefTreeRow<TRef>.Folder(folder.Path, folder.Name, folder.Depth, folder.Count));
                    if (isCollapsed?.Invoke(folder.Path) != true)
                        stack.Push((folder, 0));
                    break;
            }
        }

        return rows;
    }

    /// <summary>A folder while the tree is built: its leaves and folders in the order they first appear.</summary>
    private sealed class Node<TRef>(string path, string name, int depth)
    {
        private readonly Dictionary<string, Node<TRef>> _children = new(StringComparer.Ordinal);

        public string Path { get; } = path;
        public string Name { get; } = name;
        public int Depth { get; } = depth;

        /// <summary>The refs under it.</summary>
        public int Count { get; set; }

        /// <summary>Leaf rows and folder nodes.</summary>
        public List<object> Entries { get; } = [];

        /// <summary>Its folder named <paramref name="child"/>, made (and listed) on first use. Its path is made once,
        /// from this folder's.</summary>
        public Node<TRef> Child(string child)
        {
            if (!_children.TryGetValue(child, out Node<TRef>? node))
            {
                node = new Node<TRef>(Depth < 0 ? child : Path + "/" + child, child, Depth + 1);
                _children[child] = node;
                Entries.Add(node);
            }

            return node;
        }
    }
}
