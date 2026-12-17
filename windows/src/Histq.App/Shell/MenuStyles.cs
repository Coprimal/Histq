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
/// <c>DestructiveFillColor</c>, resting, hovered, pressed and keyboard-focused alike (the SwiftUI menus' destructive role
/// keeps its red under the highlight; M11 task 13.2): the item's own resources override the MenuFlyoutItem template's
/// <c>MenuFlyoutItemForegroundPointerOver</c> and <c>MenuFlyoutItemForegroundPressed</c> (its PointerOver state is also
/// the keyboard focus's, WinUI's generic.xaml), which it sets on its text and icon. Its Disabled state keeps the theme's
/// own foreground, so an item that is off stays grey. Its text, and so its automation name, are unchanged. UI thread.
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
        // Lightweight styling: the template's hover and press states read these keys from the item first.
        item.Resources["MenuFlyoutItemForegroundPointerOver"] = DestructiveBrush;
        item.Resources["MenuFlyoutItemForegroundPressed"] = DestructiveBrush;
        return item;
    }
}
