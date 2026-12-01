using AdhdTimeOrganizer.ActivityTracking.Desktop.Models;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Services;
using Xunit;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Tests;

/// <summary>
/// What a screen reader and the keyboard get from Settings and Privacy (prompt 22, review L17). The forms are built, never
/// shown: their look is checked by eye. A new row that forgets a name, or reuses a tab's mnemonic, fails here.
/// </summary>
public class FormAccessibilityTests
{
    [Fact]
    public void Settings_EveryField_HasAName_ThatSaysWhatItSwitches()
    {
        using var form = Settings();

        var fields = Descendants(form).Where(IsField).ToList();
        Assert.NotEmpty(fields);
        foreach (var field in fields)
        {
            Assert.False(string.IsNullOrWhiteSpace(field.AccessibleName), $"{field.GetType().Name} has no accessible name");
            Assert.NotEqual("On", field.AccessibleName);
            Assert.DoesNotContain("&", field.AccessibleName);
        }
        Assert.Equal(fields.Count, fields.Select(f => f.AccessibleName).Distinct().Count());
    }

    [Fact]
    public void Settings_TheSwitchesThatSayOn_AreNamedAfterTheirRow()
    {
        using var form = Settings();

        var names = Descendants(form).OfType<CheckBox>().Where(c => c.Text == "On").Select(c => c.AccessibleName).ToList();

        Assert.Equal(["Start ramp", "Block-end warning", "Away question", "Upload problem notices", "Evening review of unmapped time", "Still-paused reminder",
            "Hyperfocus nudges", "Drift nudges", "Back to what you were doing", "Time chime"], names);
    }

    [Fact]
    public void Settings_Mnemonics_AreUniqueOnEachTab_AndNoneTakesSave()
    {
        using var form = Settings();

        foreach (var page in Descendants(form).OfType<TabPage>())
        {
            var keys = Descendants(page).Select(c => Mnemonic(c.Text)).OfType<char>().ToList();
            Assert.NotEmpty(keys);
            Assert.Equal(keys.Count, keys.Distinct().Count());
            Assert.DoesNotContain('s', keys);
        }
    }

    [Fact]
    public void Settings_AFieldWithAHint_DescribesItselfWithIt()
    {
        using var form = Settings();

        var drift = Descendants(form).Single(c => c.AccessibleName == "Drift nudges");

        Assert.StartsWith("When your planner says one thing", drift.AccessibleDescription);
    }

    [Theory]
    [InlineData("Start &ramp:", "Start ramp")]
    [InlineData("Stay quiet while:", "Stay quiet while")]
    [InlineData("Same a&pp, nudge after (min):", "Same app, nudge after (min)")]
    [InlineData("Tom && Jerry:", "Tom & Jerry")]
    public void NameOf_DropsTheMnemonicAndColon(string label, string expected) =>
        Assert.Equal(expected, FormAccessibility.NameOf(label));

    [Fact]
    public void Privacy_Mnemonics_AreUnique_AndTheFieldsAreNamed()
    {
        using var form = new PrivacyForm(new AppConfig { FilePath = TempConfigPath() });

        var keys = Descendants(form).Select(c => Mnemonic(c.Text)).OfType<char>().ToList();
        Assert.Equal(['h', 'w', 'r', 's'], keys);

        Assert.Equal("Private and hidden-title windows", Descendants(form).OfType<ComboBox>().Single().AccessibleName);
        var grid = Descendants(form).OfType<DataGridView>().Single();
        Assert.Equal("Your rules on this computer", grid.AccessibleName);
        Assert.False(string.IsNullOrWhiteSpace(grid.AccessibleDescription));
        Assert.All(grid.Columns.Cast<DataGridViewColumn>(), column => Assert.False(string.IsNullOrWhiteSpace(column.ToolTipText)));
    }

    private static SettingsForm Settings() =>
        new(new AppConfig { FilePath = TempConfigPath() }, [new ChimeCandidate("activity:1", "Thesis", IsDistraction: false)]);

    internal static string TempConfigPath() => Path.Combine(Path.GetTempPath(), $"form-accessibility-{Guid.NewGuid():N}.json");

    private static bool IsField(Control c) => c is CheckBox or TextBox or NumericUpDown or ComboBox or CheckedListBox;

    /// <summary>Not into a field: a NumericUpDown's own edit box is its inside, named by the field.</summary>
    internal static IEnumerable<Control> Descendants(Control root)
    {
        foreach (Control child in root.Controls)
        {
            yield return child;
            if (IsField(child)) continue;
            foreach (var grandchild in Descendants(child)) yield return grandchild;
        }
    }

    internal static char? Mnemonic(string text)
    {
        for (var i = 0; i < text.Length - 1; i++)
        {
            if (text[i] != '&') continue;
            if (text[i + 1] == '&') { i++; continue; }
            return char.ToLowerInvariant(text[i + 1]);
        }
        return null;
    }
}
