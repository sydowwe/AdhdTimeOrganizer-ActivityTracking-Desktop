using System.Diagnostics;
using Xunit;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Tests;

/// <summary>The one display name (prompt 22.5, review L17), and the names that must not change with it.</summary>
public class AppNameTests
{
    /// <summary>What Task Manager and Startup apps read off the exe: the full name, set in the csproj.</summary>
    [Fact]
    public void TheExe_CarriesTheFullName_ButKeepsItsOwn()
    {
        var info = FileVersionInfo.GetVersionInfo(typeof(AppName).Assembly.Location);

        Assert.Equal(AppName.Full, info.FileDescription);
        Assert.Equal(AppName.Full, info.ProductName);
        Assert.Equal("AdhdTimeOrganizer", typeof(AppName).Assembly.GetName().Name);
    }
}
