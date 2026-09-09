namespace ImageToolkit.App.Tests;

public sealed class InstallerScriptTests
{
    [Fact]
    public void Installer_default_version_matches_application_version()
    {
        var repositoryRoot = Path.GetFullPath(
            Path.Combine(
                AppContext.BaseDirectory,
                "..",
                "..",
                "..",
                "..",
                ".."));
        var project = File.ReadAllText(
            Path.Combine(
                repositoryRoot,
                "src",
                "ImageToolkit.App",
                "ImageToolkit.App.csproj"));
        var installer = File.ReadAllText(
            Path.Combine(repositoryRoot, "installer", "ImageToolkit.iss"));

        Assert.Contains("<Version>3.1.0</Version>", project);
        Assert.Contains("<AssemblyVersion>3.1.0.0</AssemblyVersion>", project);
        Assert.Contains("<FileVersion>3.1.0.0</FileVersion>", project);
        Assert.Contains("#define MyAppVersion \"3.1.0\"", installer);
    }

    [Fact]
    public void Uninstaller_uses_styled_custom_forms_instead_of_message_boxes()
    {
        var script = ReadScript();

        Assert.Contains("WizardStyle=modern dark polar includetitlebar", script);
        Assert.Contains("CreateCustomForm(ScaleX(", script);
        Assert.Contains("TNewCheckBox.Create", script);
        Assert.Contains("ShowCleanupConfirmation", script);
        Assert.Contains("ShowCleanupFailure", script);
        Assert.DoesNotContain("MsgBox(", script);
        Assert.DoesNotContain("TaskDialogMsgBox(", script);
        Assert.DoesNotContain("[UninstallDelete]", script);
    }

    [Fact]
    public void Uninstaller_defaults_to_retention_and_explains_irreversible_scopes()
    {
        var selection = Section("function ShowCleanupSelection", "function InitializeUninstall");
        Assert.Contains("AssistantCheck.Checked := False;", selection);
        Assert.Contains("AllDataCheck.Checked := False;", selection);
        Assert.Contains("清除AI助手知识与记录", selection);
        Assert.Contains("清除全部用户数据", selection);
        Assert.Contains("不可恢复", selection);
        Assert.Contains("assistant-models", selection);
        Assert.Contains("原图", selection);
        Assert.Contains("配置", selection);
        Assert.Contains("抠图模型", selection);
        Assert.Contains(".db", selection);
        Assert.Contains("journal", selection);
        Assert.Contains("json", selection);
        Assert.Contains("互斥", selection);
        Assert.Contains("SelectedCleanup := cleanupNone;", selection);
        Assert.Contains("if not ShowCleanupConfirmation", selection);
        Assert.Contains("CancelButton.Default := True;", selection);

        var changed = Section("procedure CleanupSelectionChanged", "function ShowCleanupSelection");
        Assert.Contains("if (Sender = AssistantCheck) and AssistantCheck.Checked then", changed);
        Assert.Contains("AllDataCheck.Checked := False;", changed);
        Assert.Contains("if (Sender = AllDataCheck) and AllDataCheck.Checked then", changed);
        Assert.Contains("AssistantCheck.Checked := False;", changed);
    }

    [Fact]
    public void Uninstaller_requires_second_confirmation_with_safe_keyboard_default()
    {
        var confirmation = Section("function ShowCleanupConfirmation", "procedure ShowCleanupFailure");
        Assert.Contains("不可恢复", confirmation);
        Assert.Contains("CleanupDirectory(Scope)", confirmation);
        Assert.Contains("CancelButton.Default := True;", confirmation);
        Assert.Contains("CancelButton.Cancel := True;", confirmation);
        Assert.Contains("Form.ShowModal = mrOk", confirmation);
    }

    [Fact]
    public void Silent_uninstall_cannot_select_or_execute_cleanup()
    {
        var initialize = Section("function InitializeUninstall", "procedure CurUninstallStepChanged");
        Assert.Contains("SelectedCleanup := cleanupNone;", initialize);
        AssertBefore(initialize, "if UninstallSilent then", "ShowCleanupSelection");
        Assert.Contains("exit;", initialize);

        var cleanup = Section("procedure CurUninstallStepChanged", null);
        AssertBefore(cleanup, "if UninstallSilent then", "DeleteSelectedUserData");
        Assert.Contains("exit;", cleanup);
        Assert.Contains("(CurUninstallStep = usPostUninstall) and", cleanup);
        Assert.Contains("(SelectedCleanup <> cleanupNone)", cleanup);
    }

    [Fact]
    public void Cleanup_targets_are_fixed_and_never_read_from_config_or_command_line()
    {
        var target = Section("function CleanupDirectory", "function NewCleanupForm");
        Assert.Contains("ExpandConstant('{localappdata}\\ImageToolkit\\assistant')", target);
        Assert.Contains("ExpandConstant('{localappdata}\\ImageToolkit')", target);
        Assert.Contains("Result := '';", target);
        Assert.DoesNotContain("assistant-models", target);
        Assert.DoesNotContain("{param:", ReadScript());
        Assert.DoesNotContain("GetIniString", ReadScript());
        Assert.DoesNotContain("LoadStringFromFile", ReadScript());
    }

    [Fact]
    public void Cleanup_rejects_reparse_points_in_ancestors_and_descendants_and_fails_closed()
    {
        var script = ReadScript();
        Assert.Contains("GetFileAttributesW@kernel32.dll", script);
        var chain = Section("function IsSafeDirectoryChain", "function IsSafeCleanupTree");
        Assert.Contains("FILE_ATTRIBUTE_REPARSE_POINT", chain);
        Assert.Contains("INVALID_FILE_ATTRIBUTES", chain);
        Assert.Contains("ExtractFileDir", chain);
        Assert.Contains("IsSafeDirectoryChain(Parent)", chain);

        var tree = Section("function IsSafeCleanupTree", "procedure DeleteSelectedUserData");
        Assert.Contains("FILE_ATTRIBUTE_REPARSE_POINT", tree);
        Assert.Contains("IsSafeDirectoryChain(Directory)", tree);
        Assert.Contains("IsSafeCleanupTree(", tree);
        Assert.Contains("FindClose", tree);
        Assert.Contains("MaxCleanupDepth", tree);
        Assert.Contains("MaxCleanupEntries", tree);

        var deletion = Section("procedure DeleteSelectedUserData", "procedure CleanupSelectionChanged");
        AssertBefore(deletion, "IsSafeDirectoryChain", "DelTree(");
        AssertBefore(deletion, "IsSafeCleanupTree", "DelTree(");
        Assert.Contains("CleanupDirectory(Scope)", deletion);
        Assert.Contains("ShowCleanupFailure", deletion);
    }

    [Fact]
    public void Cleanup_removes_entire_dedicated_tree_and_reports_failure_without_claiming_success()
    {
        var deletion = Section("procedure DeleteSelectedUserData", "procedure CleanupSelectionChanged");
        Assert.Contains("not DelTree(Directory, True, True, True)", deletion);
        Assert.Contains("ShowCleanupFailure", deletion);
        Assert.DoesNotContain("删除成功", ReadScript());
        Assert.DoesNotContain("清理成功", ReadScript());
        Assert.DoesNotContain("RestartReplace", ReadScript());
        var failure = Section("procedure ShowCleanupFailure", "function IsSafeDirectoryChain");
        Assert.Contains("未能彻底清除", failure);
        Assert.Contains("可能已删除部分", failure);
        Assert.Contains("NewCleanupForm(", failure);
    }

    private static string ReadScript() => File.ReadAllText(Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "installer", "ImageToolkit.iss")));

    // These are source-contract checks, not execution of the destructive Pascal code.
    private static string Section(string start, string? end)
    {
        var script = ReadScript();
        var startIndex = script.IndexOf(start, StringComparison.Ordinal);
        Assert.True(startIndex >= 0, $"Missing script section: {start}");
        var endIndex = end is null ? script.Length : script.IndexOf(end, startIndex, StringComparison.Ordinal);
        Assert.True(endIndex > startIndex, $"Missing end of script section: {end}");
        return script[startIndex..endIndex];
    }

    private static void AssertBefore(string text, string first, string second)
    {
        var firstIndex = text.IndexOf(first, StringComparison.Ordinal);
        var secondIndex = text.IndexOf(second, StringComparison.Ordinal);
        Assert.True(firstIndex >= 0 && secondIndex > firstIndex,
            $"Expected '{first}' before '{second}'.");
    }
}
