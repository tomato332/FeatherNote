using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace MiniNotion;

public sealed class PageNode
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public required bool IsFolder { get; init; }
    public string Icon => IsFolder ? "📁" : "📄";
    public ObservableCollection<PageNode> Children { get; } = [];
}

public static class PageTreeBuilder
{
    public static List<PageNode> Build(List<string> folders, List<string> titles)
    {
        var roots = new List<PageNode>();
        var folderMap = new Dictionary<string, PageNode>(StringComparer.OrdinalIgnoreCase);

        PageNode EnsureFolder(string relPath)
        {
            if (folderMap.TryGetValue(relPath, out var existing))
                return existing;

            int slash = relPath.LastIndexOf('/');
            string name = slash >= 0 ? relPath[(slash + 1)..] : relPath;
            var node = new PageNode { Name = name, FullPath = relPath, IsFolder = true };
            folderMap[relPath] = node;

            if (slash >= 0)
                EnsureFolder(relPath[..slash]).Children.Add(node);
            else
                roots.Add(node);

            return node;
        }

        foreach (string folder in folders)
            EnsureFolder(folder);

        foreach (string title in titles)
        {
            int slash = title.LastIndexOf('/');
            string name = slash >= 0 ? title[(slash + 1)..] : title;
            var fileNode = new PageNode { Name = name, FullPath = title, IsFolder = false };

            if (slash >= 0)
                EnsureFolder(title[..slash]).Children.Add(fileNode);
            else
                roots.Add(fileNode);
        }

        return roots;
    }
}
