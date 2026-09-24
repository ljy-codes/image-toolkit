using System.Xml.Linq;

namespace ImageToolkit.App.Tests;

public sealed class UiPolishTests
{
    [Fact]
    public void Knowledge_model_answers_have_collapsed_selectable_evidence_and_explicit_model_setup()
    {
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var doc = XDocument.Load(Source("Views/AssistantPanel.xaml"));
        var evidence = Assert.Single(doc.Descendants(p + "Expander"),
            e => (string?)e.Attribute(x + "Name") == "AnswerEvidence");
        Assert.Equal("False", (string?)evidence.Attribute("IsExpanded"));
        Assert.Contains("HasEvidence", (string?)evidence.Attribute("Visibility"));
        var content = Assert.Single(evidence.Descendants(p + "TextBox"));
        Assert.Equal("{Binding EvidenceDetails}", (string?)content.Attribute("Text"));
        Assert.Equal("True", (string?)content.Attribute("IsReadOnly"));
        Assert.Contains(doc.Descendants(p + "Button"),
            e => (string?)e.Attribute("Command") == "{Binding OpenModelSettingsCommand}");
        var conversation = Assert.Single(doc.Descendants(p + "ListBox"),
            e => (string?)e.Attribute(x + "Name") == "ConversationList");
        Assert.Equal("Pixel", (string?)conversation.Attribute("VirtualizingPanel.ScrollUnit"));
    }
    private static string Source(string relative) => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "ImageToolkit.App", relative));

    [Fact]
    public void Refinement_0909_entry_has_static_navy_core_color_orbits_and_readable_build_stamp()
    {
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var doc = XDocument.Load(Source("MainWindow.xaml"));
        var style = Assert.Single(doc.Descendants(p + "Style"),
            e => (string?)e.Attribute(x + "Key") == "AssistantEntryButton");
        foreach (var size in new[] { "Width", "Height", "MinWidth", "MinHeight" })
            Assert.Equal("56", (string?)Assert.Single(style.Elements(p + "Setter"),
                e => (string?)e.Attribute("Property") == size).Attribute("Value"));
        foreach (var name in new[] { "Core", "Orbit", "InnerOrbit", "Glow", "FocusRing" })
        {
            var decoration = Assert.Single(style.Descendants(p + "Ellipse"),
                e => (string?)e.Attribute(x + "Name") == name);
            Assert.Equal("False", (string?)decoration.Attribute("IsHitTestVisible"));
        }
        Assert.Contains(style.Descendants(p + "LinearGradientBrush"),
            e => e.Elements(p + "GradientStop").Count() >= 3);
        Assert.NotEmpty(style.Descendants(p + "RadialGradientBrush"));
        Assert.DoesNotContain(style.Descendants(), e => e.Name.LocalName.Contains("Animation", StringComparison.Ordinal)
                                                       || e.Name.LocalName == "Storyboard");
        foreach (var state in new[] { "IsMouseOver", "IsKeyboardFocused" })
            Assert.Contains(style.Descendants(p + "Trigger"), e => (string?)e.Attribute("Property") == state);
        var stamp = Assert.Single(doc.Descendants(p + "TextBlock"),
            e => (string?)e.Attribute(x + "Name") == "BuildStamp");
        Assert.Equal("3.2.0", (string?)stamp.Attribute("Text"));
        Assert.Equal("12", (string?)stamp.Attribute("FontSize"));
        Assert.Equal("{DynamicResource TextSecondaryBrush}", (string?)stamp.Attribute("Foreground"));
    }

    [Fact]
    public void User_dialog_service_uses_owned_dark_dialog_instead_of_message_box()
    {
        var source = File.ReadAllText(Source("Services/UserDialogService.cs"));
        Assert.DoesNotContain("MessageBox", source);
        Assert.Contains("DarkDialog", source);
        Assert.Contains("Owner", source);
        Assert.Contains("Dispatcher", source);
        Assert.True(source.IndexOf("var previousMainWindow", StringComparison.Ordinal) <
                    source.IndexOf("new DarkDialog", StringComparison.Ordinal));
    }

    [Fact]
    public void Parameter_tabs_have_explicit_semantic_roles_and_readable_heading()
    {
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var doc = XDocument.Load(Source("MainWindow.xaml"));
        var roles = new Dictionary<string, string>
        {
            ["参数方案"] = "Preset", ["基础处理"] = "Basic", ["AI 与背景"] = "Ai",
            ["输出"] = "Output", ["元数据"] = "Metadata", ["外观"] = "Appearance"
        };
        foreach (var (header, role) in roles)
        {
            var tab = Assert.Single(doc.Descendants(p + "TabItem"),
                e => (string?)e.Attribute("Header") == header);
            Assert.Equal("{StaticResource ParameterRoleTab}", (string?)tab.Attribute("Style"));
            Assert.Equal($"{{DynamicResource {role}TabAccentBrush}}", (string?)tab.Attribute("BorderBrush"));
            Assert.Equal($"{{DynamicResource {role}TabFillBrush}}", (string?)tab.Attribute("Background"));
        }
        var heading = Assert.Single(doc.Descendants(p + "TextBlock"),
            e => (string?)e.Attribute("Text") == "{DynamicResource SettingsText}");
        Assert.Equal("{DynamicResource TextPrimaryBrush}", (string?)heading.Attribute("Foreground"));
        foreach (var theme in new[] { "Colors.xaml", "Colors.Dark.xaml" })
        {
            var source = File.ReadAllText(Source($"Resources/{theme}"));
            foreach (var role in roles.Values)
            {
                Assert.Contains($"x:Key=\"{role}TabAccentBrush\"", source);
                Assert.Contains($"x:Key=\"{role}TabFillBrush\"", source);
            }
        }
    }
}
