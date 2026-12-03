using Jidota.Hosts;
using Jidota.Jobs;

namespace Jidota.Tests.Naming;

// Ticket 06. Expected values computed with factory.py itself (slugify, overlap, ORIGIN_* patterns).
[Trait("Category", "Unit")]
public class JobNamingTests
{
    [Fact]
    public void Subject_and_job_id_of_T4()
    {
        const string title = "Fallback warning on Windows Server 2016";

        Assert.Equal("T4 - Fallback warning on Windows Server 2016 (#36)", JobNaming.CommitSubject("T4", title, "#36"));
        Assert.Equal("003-t4-fallback-warning-windows-server", JobNaming.JobId(3, "T4", title));
        Assert.Equal("factory/003-t4-fallback-warning-windows-server", JobNaming.Branch("003-t4-fallback-warning-windows-server"));
    }

    [Theory]
    [InlineData("Fallback warning on Windows Server 2016", "fallback-warning-windows-server")]
    [InlineData("The end", "end")]
    [InlineData("A an the", "ticket")]
    [InlineData("Ünïcode — café crème brûlée", "n-code-caf-cr")]
    [InlineData("Supercalifragilisticexpialidocious-word anotherverylongwordthatgoeson x y", "supercalifragilisticexpialidocious-word")]
    [InlineData("[HUMAN] Check the IIS headers on an installed server", "human-check-iis-headers")]
    public void Slug_matches_factory_py(string title, string slug)
    {
        Assert.Equal(slug, JobNaming.Slug(title));
    }

    [Theory]
    [InlineData(1, "T12", "001-t12-")]
    [InlineData(42, "T1", "042-t1-")]
    [InlineData(1000, "T1", "1000-t1-")]
    public void Seq_has_three_digits_at_least(int seq, string ticketId, string prefix)
    {
        Assert.StartsWith(prefix, JobNaming.JobId(seq, ticketId, "Fix it"));
    }

    [Theory]
    [InlineData("../../etc")]
    [InlineData("T1/../x")]
    [InlineData("t1")]
    public void A_ticket_id_that_is_not_T_n_never_becomes_a_job_id(string ticketId)
    {
        Assert.Throws<ArgumentException>(() => JobNaming.JobId(1, ticketId, "Fix it"));
    }
}

[Trait("Category", "Unit")]
public class TouchesNamingTests
{
    private const string Shop = "github.com/contoso/shop";

    [Theory]
    [InlineData(new[] { "src/a.cs" }, new[] { "src/a.cs" }, new[] { "src/a.cs" })]                     // equal paths
    [InlineData(new[] { "installer/" }, new[] { "installer/Steps/Web.ps1" }, new[] { "installer/steps/web.ps1" })] // folder prefix
    [InlineData(new[] { "installer/Steps/Web.ps1" }, new[] { "installer/" }, new[] { "installer/steps/web.ps1" })] // either side
    [InlineData(new[] { "installer/" }, new[] { @"Installer\Steps\Web.ps1" }, new[] { "installer/steps/web.ps1" })] // case and \
    [InlineData(new[] { "./a/b.cs" }, new[] { "A/B.cs" }, new[] { "a/b.cs" })]                         // leading ./
    [InlineData(new[] { "src/a.cs", "docs/" }, new[] { "docs/x.md", "src/a.cs" }, new[] { "docs/x.md", "src/a.cs" })]
    [InlineData(new[] { "a/" }, new[] { "b/" }, new string[0])]                                         // no overlap
    [InlineData(new[] { "installer" }, new[] { "installer/x" }, new string[0])]                         // no / : not a folder
    public void Overlap_table(string[] a, string[] b, string[] shared)
    {
        Assert.Equal(shared, Touches.Overlap(Shop, a, Shop, b));
    }

    [Fact]
    public void Empty_or_missing_touches_overlap_every_ticket_of_the_repository()
    {
        Assert.Equal([Touches.NoTouches], Touches.Overlap(Shop, [], Shop, ["x"]));
        Assert.Equal([Touches.NoTouches], Touches.Overlap(Shop, ["x"], Shop, null));
        Assert.Equal([Touches.NoTouches], Touches.Overlap(Shop, null, Shop, null));
    }

    [Fact]
    public void The_same_path_in_two_repositories_does_not_overlap()
    {
        Assert.Empty(Touches.Overlap(Shop, ["src/a.cs"], "github.com/contoso/other", ["src/a.cs"]));
        Assert.Empty(Touches.Overlap(Shop, [], "dev.azure.com/contoso/shop/shop", []));
    }
}

[Trait("Category", "Unit")]
public class RemoteNamingTests
{
    [Theory]
    // ORIGIN_GH, HTTPS and SSH
    [InlineData("https://github.com/Contoso/Shop.git", "GitHub", "Contoso", null, "Shop", "github.com/contoso/shop")]
    [InlineData("https://github.com/contoso/shop", "GitHub", "contoso", null, "shop", "github.com/contoso/shop")]
    [InlineData("git@github.com:contoso/shop.git", "GitHub", "contoso", null, "shop", "github.com/contoso/shop")]
    [InlineData("ssh://git@github.com/contoso/shop.git", "GitHub", "contoso", null, "shop", "github.com/contoso/shop")]
    // ORIGIN_ADO (HTTPS), ORIGIN_ADO_SSH, ORIGIN_VS (HTTPS, with and without DefaultCollection)
    [InlineData("https://contoso@dev.azure.com/contoso/My%20Project/_git/shop", "AzureDevOps", "contoso", "My Project", "shop", "dev.azure.com/contoso/my project/shop")]
    [InlineData("git@ssh.dev.azure.com:v3/contoso/My%20Project/shop", "AzureDevOps", "contoso", "My Project", "shop", "dev.azure.com/contoso/my project/shop")]
    [InlineData("https://contoso.visualstudio.com/DefaultCollection/My%20Project/_git/shop", "AzureDevOps", "contoso", "My Project", "shop", "dev.azure.com/contoso/my project/shop")]
    [InlineData("https://contoso.visualstudio.com/proj/_git/shop/", "AzureDevOps", "contoso", "proj", "shop", "dev.azure.com/contoso/proj/shop")]
    public void Every_remote_form_is_recognised(string url, string kind, string owner, string? project, string name, string key)
    {
        var repository = RemoteRepository.Parse(url);

        Assert.Equal(new RemoteRepository(Enum.Parse<HostKind>(kind), owner, project, name), repository);
        Assert.Equal(key, repository!.Key);
    }

    [Theory]
    [InlineData("https://gitlab.com/x/y")]
    [InlineData("https://bitbucket.org/contoso/shop.git")]
    [InlineData("")]
    [InlineData("https://github.com/../shop")]                       // ".." would leave the clones folder
    [InlineData("https://dev.azure.com/contoso/p/_git/..%2F..%2Fetc")] // decoded to a separator
    public void Others_are_an_unknown_host(string url)
    {
        Assert.Null(RemoteRepository.Parse(url));
        Assert.Equal("unknown host", RemoteRepository.UnknownHost);
    }
}

[Trait("Category", "Unit")]
public class BranchNamingTests
{
    [Theory]
    [InlineData("--upload-pack=x")]
    [InlineData("-b")]
    [InlineData("")]
    [InlineData("dev..main")]
    [InlineData("dev main")]
    [InlineData("dev~1")]
    [InlineData("dev^")]
    [InlineData("refs:x")]
    [InlineData("a?b")]
    [InlineData("a*b")]
    [InlineData("a[b")]
    [InlineData(@"a\b")]
    [InlineData("a@{1}")]
    [InlineData("@")]
    [InlineData("/dev")]
    [InlineData("dev/")]
    [InlineData("dev.")]
    [InlineData("a//b")]
    [InlineData(".hidden")]
    [InlineData("feature/.x")]
    [InlineData("dev.lock")]
    [InlineData("dev\tx")]
    public void A_branch_git_refuses_or_that_starts_with_a_dash_is_rejected(string branch)
    {
        Assert.NotNull(GitRefName.Validate(branch));
    }

    [Theory]
    [InlineData("dev")]
    [InlineData("main")]
    [InlineData("feature/login-v2")]
    [InlineData("factory/003-t4-fallback-warning-windows-server")]
    [InlineData("release/1.2")]
    public void A_valid_branch_is_accepted(string branch)
    {
        Assert.Null(GitRefName.Validate(branch));
    }
}
