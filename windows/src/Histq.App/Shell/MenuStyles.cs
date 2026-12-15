// Ported from App/Graph/GraphMenus.swift at 76522de: MenuEntry's isDestructive (38-42), which the SwiftUI menus render
// as Button(role: .destructive), red text; the red is Palette.destructiveFill (App/GlassStyle.swift 63 at 76522de),
// Theme/Palette.xaml's DestructiveFillColor here. Windows: the graph rows' menus are red too (the Mac's graph menus are
// NSMenus, MenuBuilder at 76522de, which draws no destructive entry red), so every menu built from those entries agrees.
using Histq.App.Theme;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Shell;

/// <summary>
/// How a menu item looks for what it does. A destructive item (the Mac's <c>destructive: true</c> entries: Discard All
/// Changes…, Drop Stash…, Reset › Hard…, a branch's, tag's or remote branch's Delete…, a remote's Push Mirror… and
/// Remove…, a worktree's Remove… and Force Remove…, a submodule's Remove…; a WIP file's Discard Changes… or Delete
/// File… and a folder's Discard Changes in Folder… (WIPPanel.swift 163-173), the diff lines' Discard… (DiffLineTable.swift
/// 2335) and a pull request comment's Delete… (PRDetailView.swift 6727, PRTimelineView.swift 2550)) draws its text and icon in
/// <c>DestructiveFillColor</c>. Only its resting look changes: the MenuFlyoutItem template's PointerOver, Pressed and
/// Disabled states set the theme's own foreground on its text and icon, so a hovered or pressed row reads as every
/// other one and an item that is off stays grey. Its text, and so its automation name, are unchanged. UI thread.
/// </summary>
internal static class MenuStyles
{
    private static Brush? s_destructive;

    /// <summary>The destructive items' foreground, made on first use (one brush for every menu).</summary>
    private static Brush DestructiveBrush =>
        s_destructive ??= new SolidColorBrush(PaletteResources.Color("DestructiveFillColor"));

    /// <summary>Gives <paramref name="item"/> the destructive look; returns it.</summary>
    internal static MenuFlyoutItem Destructive(MenuFlyoutItem item)
    {
        item.Foreground = DestructiveBrush;
        return item;
    }
}
