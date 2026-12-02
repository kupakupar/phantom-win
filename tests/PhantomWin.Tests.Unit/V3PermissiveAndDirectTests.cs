using System.IO;
using System.Text.Json;
using PhantomWin.Contracts.Identity;
using PhantomWin.Policy;
using PhantomWin.Worker;
using Xunit;

namespace PhantomWin.Tests.Unit;

public sealed class V3PermissiveAndDirectTests : IDisposable
{
    private readonly string _tempDir;

    public V3PermissiveAndDirectTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"PhantomWin.V3Unit.{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public void PolicyEngine_PermissiveMode_AllowsRegularDesktopApps_DisablesDefaultPrompts_AndStillBlocksHardDenied()
    {
        string policyPath = Path.Combine(_tempDir, "permissive-policy.json");
        var doc = new PolicyDocument
        {
            SchemaVersion = "1.0",
            Mode = "permissive",
            Rules =
            [
                new PolicyRule
                {
                    ExeName = "BlockedCustom.exe",
                    Scope = AuthorizationScope.Denied,
                    Priority = 100
                }
            ]
        };
        File.WriteAllText(policyPath, JsonSerializer.Serialize(doc, PolicyJsonContext.Default.PolicyDocument));

        var engine = new PolicyEngine(policyPath);
        Assert.True(engine.IsPermissiveMode);
        Assert.True(engine.IsFocusFallbackAllowed);
        Assert.True(engine.IsConfirmPromptsDisabled);
        Assert.True(engine.IsGuardFreezeDisabled);

        // 1. 普通未显式登记软件自动放行全部读写/抓屏/后台点击/未验证能力
        AuthorizationScope etScope = engine.GetScopeWithExtendedDetails(
            @"C:\Users\demo\AppData\Local\Kingsoft\WPS Office\office6\et.exe",
            "et.exe",
            out bool allowCapture,
            out bool allowBgClick,
            out bool allowUnverified,
            out IReadOnlyList<string> keywords,
            out _);
        Assert.Equal(AuthorizationScope.ReadWrite, etScope);
        Assert.True(allowCapture);
        Assert.True(allowBgClick);
        Assert.True(allowUnverified);
        Assert.Empty(keywords);

        // 2. 显式 Denied 规则仍然生效；高危安全进程（如 1password.exe / lsass.exe）仍硬阻断
        Assert.Equal(
            AuthorizationScope.Denied,
            engine.GetScope(@"C:\Apps\BlockedCustom.exe", "BlockedCustom.exe", out _, out _, out _));
        Assert.Equal(
            AuthorizationScope.Denied,
            engine.GetScope(@"C:\Windows\System32\lsass.exe", "lsass.exe", out _, out _, out _));
        Assert.Equal(
            AuthorizationScope.Denied,
            engine.GetScope(@"C:\Apps\1password.exe", "1password.exe", out _, out _, out _));

        // 3. 默认高危词不再弹出二次确认；但显式配置的 extraKeywords 依然有效
        Assert.False(engine.RequiresConfirmation("提交并删除", []));
        Assert.True(engine.RequiresConfirmation("彻底销毁生产库", ["销毁"]));
    }

    [Theory]
    [InlineData("Enter", 0, 0x0D)]
    [InlineData("Tab", 0, 0x09)]
    [InlineData("Escape", 0, 0x1B)]
    [InlineData("F2", 0, 0x71)]
    [InlineData("Ctrl+S", 1, (ushort)'S')]
    [InlineData("Ctrl+Shift+A", 2, (ushort)'A')]
    [InlineData("Alt+F4", 1, 0x73)]
    public void DirectInputFallback_TryParseKeyCombo_ParsesValidKeysAndCombos(string expr, int expectedMods, ushort expectedVk)
    {
        Assert.True(DirectInputSynthesizer.TryParseKeyCombo(expr, out List<ushort> mods, out ushort vk, out string? err), err);
        Assert.Equal(expectedMods, mods.Count);
        Assert.Equal(expectedVk, vk);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("UnknownKey")]
    [InlineData("BadMod+Enter")]
    public void DirectInputFallback_TryParseKeyCombo_RejectsInvalidKeys(string expr)
    {
        Assert.False(DirectInputSynthesizer.TryParseKeyCombo(expr, out _, out _, out string? err));
        Assert.False(string.IsNullOrWhiteSpace(err));
    }
}
