using System.Collections.Generic;
using System.Linq;
using Moq;
using TrustSP.Models.Search;
using TrustSP.Models.Toolkit;
using TrustSP.Models.VersionActivity;
using TrustSP.Services.Implementations;
using TrustSP.Services.Interfaces;
using TrustSP.Views.Pages;
using Xunit;

namespace TrustSP.Tests
{
    /// <summary>搜索匹配规则：名称、位置、关键词；多个词须同时命中；最多返回指定条数。</summary>
    public class SearchServiceTests
    {
        private static SearchService CreateService()
        {
            var toolkit = new Mock<IToolkitService>();
            toolkit.Setup(t => t.GetTools()).Returns(new ToolkitToolDescriptor[0]);

        var catalog = new Mock<IVersionActivityCatalogService>();
        catalog.Setup(c => c.Activities).Returns(new List<VersionActivityInfo>
        {
            new() { Id = "fishing-catch-battle", Title = "鱼获大作战", Description = "捕鱼小游戏", Tags = new List<string> { "版本活动" } },
            new() { Id = "other", Title = "其他活动", Description = "无关内容" },
        });

        return new SearchService(toolkit.Object, catalog.Object);
    }

    [Fact]
    public void Fish_FindsFishingCatchBattleActivity()
    {
        var service = CreateService();

        var (items, total) = service.Search("鱼");

        Assert.Equal(1, total);
        Assert.Equal("activity:fishing-catch-battle", items[0].Id);
    }

    [Fact]
    public void MultipleTerms_MustAllMatch()
    {
        var service = CreateService();

        var (items, total) = service.Search("按键 测试");

        Assert.Equal(1, total);
        Assert.Equal("start.keytest", items[0].Id);
        Assert.Equal(0, service.Search("按键 钓鱼").Total);
    }

    [Fact]
    public void MatchIsCaseInsensitive_AndSortsNameHitsFirst()
    {
        var service = CreateService();

        var (items, _) = service.Search("LOG");

        Assert.Equal("start.log", items[0].Id);
    }

    [Fact]
    public void ResultCount_IsCapped()
    {
        var service = CreateService();

        var (items, total) = service.Search("截图", 2);

        Assert.Equal(2, items.Count);
        Assert.True(total > items.Count);
    }

    [Fact]
    public void ActivityEntry_JumpsToItsOwnAnchor()
    {
        var service = CreateService();

        var (items, total) = service.Search("鱼获大作战");

        Assert.Equal(1, total);
        Assert.Equal(typeof(VersionActivityPage), items[0].PageType);
        Assert.Equal("fishing-catch-battle", items[0].AnchorId);
    }
}
}
