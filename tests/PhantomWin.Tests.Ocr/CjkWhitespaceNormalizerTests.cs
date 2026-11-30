using Xunit;

namespace PhantomWin.Tests.Ocr;

public sealed class CjkWhitespaceNormalizerTests
{
    [Theory]
    [InlineData("确 定 提 交 后 台 测 试", "确定提交后台测试")]
    [InlineData("取 消  设 置  中 文 识 别 验 证", "取消设置中文识别验证")]
    [InlineData("PhantomWin 26100", "PhantomWin 26100")]
    [InlineData("Click Submit Button", "Click Submit Button")]
    [InlineData("后 台 测 试 PhantomWin 26100 中 文 识 别", "后台测试 PhantomWin 26100 中文识别")]
    [InlineData("WgcTarget-Canvas-occluded 确 定 提 交 PhantomWin 26100 count:0", "WgcTarget-Canvas-occluded 确定提交 PhantomWin 26100 count:0")]
    [InlineData("确 定 ， 请 查 看 PhantomWin 26100 ！", "确定，请查看 PhantomWin 26100！")]
    [InlineData("  点击   Save File   按钮  ", "点击 Save File 按钮")]
    [InlineData("测 试 （ OK ） 完 成", "测试（OK）完成")]
    [InlineData("", "")]
    [InlineData("   \t  ", "")]
    public void NormalizeSingleLine_RemovesChinesePseudoSpacesWhilePreservingEnglishReadability(
        string raw,
        string expected)
    {
        string actual = PhantomWin.Ocr.CjkWhitespaceNormalizer.NormalizeSingleLine(raw);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Normalize_PreservesMultilineStructureAndSurrogateCjkPairs()
    {
        string raw = "确 定 提 交 PhantomWin 26100\r\n   Hello   World \r\n \r\n 𠀀 𠀁 测 试  ";
        string normalized = PhantomWin.Ocr.CjkWhitespaceNormalizer.Normalize(raw);

        Assert.Equal("确定提交 PhantomWin 26100\nHello World\n𠀀𠀁测试", normalized);
    }
}
