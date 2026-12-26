#nullable enable
using Microsoft.AspNetCore.Http;
using Treynessen.SettingsManagement;
using Xunit;

namespace StoreCMS.UnitTests;

public class AdminPanelAddressTests
{
    [Theory]
    [InlineData("Admin", "admin")]
    [InlineData("/Management_Panel/", "management_panel")]
    [InlineData("A", "a")]
    [InlineData("", null)]
    [InlineData("/", null)]
    [InlineData("//admin", null)]
    [InlineData("admin//", null)]
    [InlineData("/MY/New/Admin/", "my/new/admin")]
    [InlineData("/system/management/panel_2026", "system/management/panel_2026")]
    [InlineData("/private/control-panel", "private/control-panel")]
    [InlineData("my//admin", null)]
    [InlineData("my/./admin", null)]
    [InlineData("my/../admin", null)]
    [InlineData("my/%2F/admin", null)]
    [InlineData("sub\\admin", null)]
    [InlineData(" admin", null)]
    [InlineData("admin\n", null)]
    [InlineData("_admin", "_admin")]
    [InlineData("admin-", "admin-")]
    [InlineData("%61dmin", null)]
    [InlineData("админ", null)]
    [InlineData("https://store.example/admin", null)]
    [InlineData("admin?key=1", null)]
    [InlineData("admin#fragment", null)]
    public void NormalizesAdminPath(string input, string? expected) =>
        Assert.Equal(expected, AdminPanelAddress.Normalize(input));

    [Fact]
    public void EnforcesMaximumLength()
    {
        string relative = "my/" + new string('a', 252);
        Assert.Equal(relative, AdminPanelAddress.Normalize("/" + relative.ToUpperInvariant() + "/"));
        Assert.Null(AdminPanelAddress.Normalize(relative + "a"));
    }

    [Theory]
    [InlineData("/PANEL", true)]
    [InlineData("/panel/", true)]
    [InlineData("/panel/child", false)]
    [InlineData("/administrator", false)]
    public void MatchesOnlyTheAdministrativeSegment(string path, bool matches) =>
        Assert.Equal(matches, new AdminPanelAddress("panel").Matches(new PathString(path)));

    [Theory]
    [InlineData("/MY/New/Admin/", true)]
    [InlineData("/my/new", false)]
    [InlineData("/my/new/admin/help", false)]
    [InlineData("/my/new/administrator", false)]
    public void MatchesExactNestedRoute(string path, bool matches) =>
        Assert.Equal(matches, new AdminPanelAddress("my/new/admin").Matches(new PathString(path)));

    [Theory]
    [InlineData("/%70anel?x=1", true)]
    [InlineData("/section/../panel", true)]
    [InlineData("/panel/child", false)]
    [InlineData("https://shop.example/PANEL/#section", true)]
    [InlineData("//shop.example/panel", true)]
    [InlineData("https://other.example/panel", false)]
    public void DetectsLocalRedirectsToAdministrativeAddress(string target, bool matches) =>
        Assert.Equal(matches, AdminPanelAddress.RedirectsTo(target, "panel", new HostString("shop.example")));
}
