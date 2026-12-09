namespace DevDash.Hub.Tests;

/// <summary>
/// A copy button says "Copied" for a moment. A second click inside that moment used to save "Copied" as the label to
/// go back to, so the button said "Copied" for good. There is no browser in these tests; this reads the script.
/// </summary>
public sealed class CopyButtonTests
{
    private static readonly string Script = File.ReadAllText(Path.Combine(ModalTests.RepoRoot(), "src", "DevDash.Hub", "wwwroot", "app.js"));

    [Fact]
    public void The_label_to_go_back_to_is_saved_only_while_the_button_shows_its_own_label()
    {
        var save = Script.IndexOf("button.dataset.copyLabel = button.textContent", StringComparison.Ordinal);
        var guard = Script.LastIndexOf("if (!button.classList.contains('copied'))", save, StringComparison.Ordinal);

        Assert.True(save > 0 && guard > 0 && save - guard < 80, "the label is saved only when the button is not already showing Copied");
        Assert.Contains("button.textContent = button.dataset.copyLabel", Script);
        Assert.DoesNotContain("const label = button.textContent", Script);
    }

    [Fact]
    public void Each_click_restarts_the_one_timer()
    {
        Assert.Contains("clearTimeout(timers.get(button))", Script);
        Assert.Contains("timers.set(button, setTimeout(", Script);
    }
}
