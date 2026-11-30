using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 崩溃转储的"哪些异常码算致命"白名单(2026-11-29 补全)。
///
/// ★ 为什么要单测: 白名单少一项的后果是"真崩溃了却没有转储", 而且线上完全看不出来 ——
///   用户只会说"又闪退了", 我们手里仍然一个文件都没有。
/// </summary>
public class CrashDumpServiceTests
{
    [Theory]
    [InlineData(0xC0000005u)]   // ACCESS_VIOLATION          —— libmpv 最常见
    [InlineData(0xC0000006u)]   // IN_PAGE_ERROR
    [InlineData(0xC0000017u)]   // NO_MEMORY
    [InlineData(0xC000009Au)]   // INSUFFICIENT_RESOURCES
    [InlineData(0xC00000FDu)]   // STACK_OVERFLOW
    [InlineData(0xC0000374u)]   // HEAP_CORRUPTION
    [InlineData(0xC0000409u)]   // STACK_BUFFER_OVERRUN / fail-fast
    [InlineData(0xC000041Du)]   // FATAL_USER_CALLBACK_EXCEPTION
    [InlineData(0xC0000602u)]   // FAIL_FAST_EXCEPTION
    [InlineData(0x80131506u)]   // CLR ExecutionEngineException (CoreCLR fail-fast)
    public void 致命异常码会写转储(uint code)
        => Assert.True(CrashDumpService.IsFatalExceptionCode(code));

    [Theory]
    [InlineData(0x80000003u)]   // 断点
    [InlineData(0xE06D7363u)]   // C++ EH
    [InlineData(0xE0434352u)]   // CLR 托管异常
    [InlineData(0xC000027Bu)]   // STOWED_EXCEPTION: WebView2/WinRT 首次机会控制流, 不 dump
    [InlineData(0x406D1388u)]   // SetThreadName
    [InlineData(0x00000000u)]   // 无异常
    public void 正常控制流异常不写转储(uint code)
        => Assert.False(CrashDumpService.IsFatalExceptionCode(code));
}
