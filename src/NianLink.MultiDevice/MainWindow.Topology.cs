using System.Windows.Controls;

namespace NianLink.MultiDevice;

public partial class MainWindow
{
    /// <summary>原设备页「拓扑总览」条已被原型设备页的显示器接口条取代；
    /// 设备拓扑现在是独立页面（MainWindow.TopologyPage.cs）。保留空实现避免调用点报错。</summary>
    private void RefreshTopologyOverview() { }
}
