using System.Text.RegularExpressions;

namespace DevDash.Hub.Tests;

/// <summary>
/// A finding card in a list that refreshes must keep its identity: without <c>@key</c>, Blazor reuses the
/// component for whatever finding now sits at that position, and an open "Run this on…" dialog would confirm
/// against a different finding. The hub has no interactive component test host, so this reads the markup.
/// </summary>
public class FindingCardKeyTests
{
    private static string Source(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DevDash.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!.FullName, "src", "DevDash.Hub", relative));
    }

    [Theory]
    [InlineData("Components/Pages/RepoDetail.razor")]
    [InlineData("Components/Pages/Cleanup.razor")]
    public void Every_finding_card_in_a_list_is_keyed_by_its_fingerprint(string page)
    {
        var cards = Regex.Matches(Source(page), @"<FindingCard\b[^>]*>");

        Assert.NotEmpty(cards);
        Assert.All(cards, card => Assert.Contains("@key=\"view.Finding.Fingerprint\"", card.Value));
    }

    [Fact]
    public void The_run_dialog_confirms_what_it_was_opened_for()
    {
        var card = Source("Components/Shared/FindingCard.razor");
        var confirm = card[card.IndexOf("private async Task ConfirmAsync()", StringComparison.Ordinal)..];
        confirm = confirm[..confirm.IndexOf("private static string StatusClass", StringComparison.Ordinal)];

        // The machine, the action and the finding all come from what was captured when the dialog opened.
        Assert.Contains("QueueAsync(machineId, action, _login, asking.Finding)", confirm);
        Assert.DoesNotContain("Finding.MachineIdFor", confirm);
        Assert.Contains("new Asking(Finding, command, Finding.MachineIdFor(command), Finding.MachineNameFor(command))", card);
    }
}
