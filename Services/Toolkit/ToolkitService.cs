using System.Collections.Generic;
using TrustSP.Models.Toolkit;
using TrustSP.Services.Interfaces;

namespace TrustSP.Services.Toolkit
{
    /// <summary>
    /// 工具箱注册表：开发者工具、DPS 统计、定位地图。
    /// </summary>
    public class ToolkitService : IToolkitService
    {
        private readonly DevToolsWindowService _devTools;

        private readonly List<ToolkitToolDescriptor> _tools = new()
        {
            new() { Key="devtools", DisplayName="开发者工具", IconName="Bug24", IsEnabled=true, Kind=ToolkitToolKind.DevTools },
            new() { Key="dps", DisplayName="DPS 统计", IconName="ChartMultiple24", IsEnabled=true, Kind=ToolkitToolKind.Placeholder },
            new() { Key="silvermap", DisplayName="定位地图", IconName="Map24", IsEnabled=true, Kind=ToolkitToolKind.SilverMap },
        };

        private readonly IDpsWindowService _dpsWindows;
        private readonly ISilverMapWindowService _silverMap;

        public ToolkitService(DevToolsWindowService devTools, IDpsWindowService dpsWindows, ISilverMapWindowService silverMap)
        {
            _devTools = devTools;
            _dpsWindows = dpsWindows;
            _silverMap = silverMap;
        }

        public IReadOnlyList<ToolkitToolDescriptor> GetTools() => _tools;

        public void Activate(ToolkitToolDescriptor tool)
        {
            if (tool == null || !tool.IsEnabled) return;
            switch (tool.Kind)
            {
                case ToolkitToolKind.DevTools:
                    _devTools.ShowDevTools();
                    break;
                case ToolkitToolKind.Placeholder when tool.Key == "dps":
                    _dpsWindows.ShowDpsAnalyzer();
                    break;
                case ToolkitToolKind.SilverMap:
                    _silverMap.ShowSilverMap();
                    break;
            }
        }
    }
}
