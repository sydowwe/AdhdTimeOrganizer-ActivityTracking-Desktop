using System.Reflection;
using Xunit;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Tests;

/// <summary>
/// The UI thread must be STA: WinForms' clipboard, the DataGridView's drop-down cells and the common dialogs throw
/// <see cref="ThreadStateException"/> on an MTA thread. Top-level statements can't carry <c>[STAThread]</c>, so the tracker
/// ran MTA from the start until prompt 26 — and nothing failed at build time. A return to top-level statements fails here.
/// </summary>
public class ProgramTests
{
    [Fact]
    public void Main_IsSTAThread()
    {
        var entryPoint = typeof(Program).Assembly.EntryPoint;

        Assert.NotNull(entryPoint);
        Assert.Equal(typeof(Program), entryPoint.DeclaringType);
        Assert.NotNull(entryPoint.GetCustomAttribute<STAThreadAttribute>());
    }
}
