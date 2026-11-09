using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Controls.Styling;
using Beutl.Extensibility;
using Beutl.Services;
using Beutl.Testing.Headless;
using FluentAvalonia.Styling;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class ThemeServiceTests
{
    [AvaloniaTest]
    [TestCase("avares://NoSuchAssembly/Missing.axaml")]
    [TestCase("avares://Beutl.HeadlessUITests/Assets/NotAResourceDictionary.axaml")]
    public void ApplyTheme_WhenResourcesAreBroken_LeavesCurrentThemeIntact(string resourceUri)
    {
        // A theme whose ResourceUri cannot be loaded must not be applied at all. Committing the
        // variant before the load means a bad extension release half-applies: the base variant
        // switches and the previous theme's resources are gone, but its brush overrides never merge.
        // A root that loads but is not an IResourceProvider is a broken theme too, not a theme without
        // resources: treating it as the latter drops the previous overrides and applies none.
        using var scope = new ThemeScope();
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        var broken = new ThemeDescriptor("test.broken", "Broken", ThemeVariant.Light, new Uri(resourceUri));
        ThemeRegistry.Register(broken);

        scope.Config.Theme.Value = "test.broken";
        Dispatcher.UIThread.RunJobs();

        Assert.That(Application.Current.RequestedThemeVariant, Is.EqualTo(ThemeVariant.Dark));
    }

    [AvaloniaTest]
    public void StartWithABrokenSelectedTheme_FallsBackToDark()
    {
        // Extensions load before ThemeService.Start, so the selected theme can already be registered
        // — and broken — at the first apply. There is no current theme to keep and nothing
        // guarantees another trigger, so bailing out would leave the app unthemed.
        using var scope = new ThemeScope();
        Application.Current!.RequestedThemeVariant = ThemeVariant.Light;

        var broken = new ThemeDescriptor(
            "test.brokenstartup", "Broken", ThemeVariant.Light, new Uri("avares://NoSuchAssembly/Missing.axaml"));
        ThemeRegistry.Register(broken);
        scope.Config.Theme.Value = "test.brokenstartup";

        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        Assert.That(Application.Current.RequestedThemeVariant, Is.EqualTo(ThemeVariant.Dark));
    }

    [AvaloniaTest]
    public void FailedReplacementOfTheActiveTheme_FallsBackInsteadOfKeepingTheEvictedOne()
    {
        // A second extension takes over the applied id with a broken theme. Keeping the old
        // descriptor would leave an evicted theme active — and its owner would never be reverted,
        // because the stale Unregister at its Unload raises no Changed.
        using var scope = new ThemeScope();
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        var first = new RecordingThemeExtension("test.evicted", "First");
        first.Load(TestShell.ExtensionContext);
        scope.Config.Theme.Value = "test.evicted";
        Dispatcher.UIThread.RunJobs();
        Assert.That(first.AppliedCount, Is.EqualTo(1), "precondition: the first owner's theme was applied");

        ThemeRegistry.Register(
            new ThemeDescriptor(
                "test.evicted", "Broken", ThemeVariant.Light, new Uri("avares://NoSuchAssembly/Missing.axaml")));
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(Application.Current!.RequestedThemeVariant, Is.EqualTo(ThemeVariant.Dark));
            Assert.That(first.RevertedCount, Is.EqualTo(1), "the evicted owner should be reverted");
        });
    }

    [AvaloniaTest]
    public void ApplyTheme_AfterFailedLoad_StillAppliesAnotherTheme()
    {
        using var scope = new ThemeScope();
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        var broken = new ThemeDescriptor(
            "test.broken2", "Broken", ThemeVariant.Light, new Uri("avares://NoSuchAssembly/Missing.axaml"));
        ThemeRegistry.Register(broken);

        scope.Config.Theme.Value = "test.broken2";
        Dispatcher.UIThread.RunJobs();

        scope.Config.Theme.Value = BuiltinThemeIds.Light;
        Dispatcher.UIThread.RunJobs();

        Assert.That(Application.Current!.RequestedThemeVariant, Is.EqualTo(ThemeVariant.Light));
    }

    [AvaloniaTest]
    public void UnregisteringActiveTheme_NotifiesItsOwner()
    {
        // Unload removes the theme from the registry before the host reverts, so resolving the owner
        // by id at notification time finds nothing and the extension never gets to release whatever
        // it set up in OnApplied.
        using var scope = new ThemeScope();
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        var ext = new RecordingThemeExtension("test.owned", "Owned");
        ext.Load(TestShell.ExtensionContext);
        scope.Config.Theme.Value = "test.owned";
        Dispatcher.UIThread.RunJobs();
        Assert.That(ext.AppliedCount, Is.EqualTo(1), "precondition: the extension's theme was applied");

        ext.Unload(TestShell.ExtensionContext);
        Dispatcher.UIThread.RunJobs();

        Assert.That(ext.RevertedCount, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public void ReregisteringActiveThemeWithNewOwner_NotifiesBothOwners()
    {
        // A package reload re-registers an equal-valued descriptor under the same id. The registry
        // keys ownership on the instance, so this is a new owner: the outgoing one must be reverted
        // and the incoming one applied, rather than the whole apply being skipped as "unchanged".
        using var scope = new ThemeScope();
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        var first = new RecordingThemeExtension("test.reload", "Reload");
        first.Load(TestShell.ExtensionContext);
        scope.Config.Theme.Value = "test.reload";
        Dispatcher.UIThread.RunJobs();
        Assert.That(first.AppliedCount, Is.EqualTo(1), "precondition: the first owner's theme was applied");

        var second = new RecordingThemeExtension("test.reload", "Reload");
        Assert.Multiple(() =>
        {
            Assert.That(second.GetThemeDescriptor(), Is.EqualTo(first.GetThemeDescriptor()),
                "precondition: the descriptors are equal-valued");
            Assert.That(second.GetThemeDescriptor(), Is.Not.SameAs(first.GetThemeDescriptor()),
                "precondition: the descriptors are distinct instances");
        });
        second.Load(TestShell.ExtensionContext);
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(second.AppliedCount, Is.EqualTo(1), "the new owner should be applied");
            Assert.That(first.RevertedCount, Is.EqualTo(1), "the outgoing owner should be reverted");
        });
    }

    // A trigger can post an apply job that fires only after the service is disposed (e.g. a test
    // failing between the trigger and its RunJobs); a dead service must not touch global state.
    [AvaloniaTest]
    public void PendingApplyJob_AfterDispose_MutatesNothing()
    {
        using var scope = new ThemeScope();
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();
        // The default theme carries a design accent, so "untouched" is that accent rather than null.
        Color? accentBeforeTrigger = scope.Theme.CustomAccentColor;

        var custom = Color.FromRgb(0x10, 0x89, 0x3E);
        scope.Config.Theme.Value = BuiltinThemeIds.Light;
        scope.Config.UseCustomAccentColor.Value = true;
        scope.Config.CustomAccentColor.Value = custom.ToString();
        scope.Service.Dispose();
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(Application.Current.RequestedThemeVariant, Is.EqualTo(ThemeVariant.Dark),
                "a pending apply job must not switch the theme after Dispose");
            Assert.That(scope.Theme.CustomAccentColor, Is.Not.EqualTo(custom),
                "a pending apply job must not seed the accent after Dispose");
            Assert.That(scope.Theme.CustomAccentColor, Is.EqualTo(accentBeforeTrigger));
        });
    }

    // OnApplied is the documented hook for apply-time resource recomputation, so it must run with this
    // theme's accent already seeded, not the outgoing one's.
    [AvaloniaTest]
    public void ThemeAccent_IsSeededBeforeTheNewOwnersOnApplied()
    {
        using var scope = new ThemeScope();
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        var accent = Color.FromRgb(0x8A, 0x2B, 0xE2);
        var ext = new RecordingThemeExtension("test.accentorder", "AccentOrder", accent);
        ext.Load(TestShell.ExtensionContext);
        scope.Config.Theme.Value = "test.accentorder";
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(ext.AppliedCount, Is.EqualTo(1), "precondition: the extension's theme was applied");
            Assert.That(ext.AccentAtApplied, Is.EqualTo(accent));
        });
    }

    // The accent picker offers the whole named-color palette, so a light accent is one click away while
    // the theme's text-on-accent tokens are authored for its own dark blue.
    [AvaloniaTest]
    public void TextOnAccent_StaysWhite_OnTheDesignAccent()
    {
        AssertAccentForeground(Color.FromRgb(0x25, 0x63, 0xEB), Colors.White);
    }

    [AvaloniaTest]
    public void TextOnAccent_TurnsBlack_OnALightAccent()
    {
        AssertAccentForeground(Color.FromRgb(0xFF, 0xB9, 0x00), Colors.Black);
    }

    // FluentAvalonia's light aliases hold static brushes, so this goes through TextOnAccentColors.axaml.
    [AvaloniaTest]
    public void TextOnAccent_TurnsBlack_OnALightAccent_InTheLightTheme()
    {
        AssertAccentForeground(Color.FromRgb(0xFF, 0xB9, 0x00), Colors.Black, BuiltinThemeIds.Light, ThemeVariant.Light);
    }

    // High contrast inherits the light theme but keeps FluentAvalonia's own brushes for these aliases.
    [AvaloniaTest]
    public void HighContrast_KeepsFluentAvaloniasAccentForeground()
    {
        using var scope = new ThemeScope();
        scope.Config.Theme.Value = BuiltinThemeIds.HighContrast;
        scope.Service.Start();
        scope.Config.UseCustomAccentColor.Value = true;
        scope.Config.CustomAccentColor.Value = Color.FromRgb(0x00, 0x37, 0xDA).ToString();
        Dispatcher.UIThread.RunJobs();

        ThemeVariant highContrast = FluentAvaloniaTheme.HighContrastTheme;
        Assert.Multiple(() =>
        {
            Assert.That(scope.Theme.TryGetResource("AccentButtonForeground", highContrast, out object? fluent), Is.True);
            Assert.That(Application.Current!.TryGetResource("AccentButtonForeground", highContrast, out object? resolved), Is.True);
            Assert.That(resolved, Is.SameAs(fluent));
        });
    }

    [AvaloniaTest]
    [TestCase(BuiltinThemeIds.Light)]
    [TestCase(BuiltinThemeIds.Dark)]
    [TestCase(FirstPartyThemeIds.DarkBorder)]
    [TestCase(BuiltinThemeIds.HighContrast)]
    public void OverlayCard_HasAnOpaqueThemeBackgroundWithoutBlur(string themeId)
    {
        using var scope = new ThemeScope();
        scope.Config.Theme.Value = themeId;
        scope.Service.Start();
        Dispatcher.UIThread.RunJobs();

        // A sharp split behind the card reveals any background showing through its fill.
        var backdrop = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            Children =
            {
                new Border { [Grid.ColumnProperty] = 0, Background = Brushes.Red },
                new Border { [Grid.ColumnProperty] = 1, Background = Brushes.Blue },
            }
        };
        var card = new Border
        {
            Classes = { "OverlayCard" },
            Width = 120,
            Height = 80,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        var window = new Window
        {
            Width = 240,
            Height = 160,
            Content = new Panel { Children = { backdrop, card } }
        };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Assert.That(card.Background, Is.InstanceOf<ISolidColorBrush>());
            Color fill = ((ISolidColorBrush)card.Background!).Color;
            var expected = ((int)fill.R, (int)fill.G, (int)fill.B);
            using WriteableBitmap frame = window.CaptureRenderedFrame()!;

            Assert.Multiple(() =>
            {
                Assert.That(card.BackdropEffect, Is.Null);
                Assert.That(fill.A, Is.EqualTo(255));
                Assert.That(HeadlessTestHelpers.ReadPixel(frame, new PixelPoint(116, 80)), Is.EqualTo(expected));
                Assert.That(HeadlessTestHelpers.ReadPixel(frame, new PixelPoint(124, 80)), Is.EqualTo(expected));
            });
        }
        finally
        {
            window.Close();
        }
    }

    // Settings written while the picker still offered an alpha slider can carry one. Applying it as-is
    // would paint a fill that lets the near-black surface through, under a foreground picked from the
    // RGB channels alone — black on black. The applied accent is opaque, so the two agree again.
    [AvaloniaTest]
