using System.Windows;
using HikingGuide.Core.Models;
using HikingGuide.Application.Guides;

namespace HikingGuide.App;

public partial class BatchMarkerEditorWindow : Window
{
    public MarkerFieldPatch? Result { get; private set; }
    private readonly HikingProject? _project;
    public BatchMarkerEditorWindow(IReadOnlyList<MapMarkerBase> markers, HikingProject? project = null)
    {
        InitializeComponent();
        _project = project;
        SelectionLabel.Text = $"已选择 {markers.Count} 个点：普通标注 {markers.Count(m => m is Waypoint)} 个，攻略节点 {markers.Count(m => m is GuideNode)} 个";
        TypeCombo.ItemsSource = Enum.GetValues<WaypointType>().Select(t => new TypeChoice(t, MarkerEditorWindow.NameOf(t))).ToArray();
        TrackCombo.ItemsSource = new[] { new TrackChoice(null,"保持原所属轨迹"), new TrackChoice(null,"未关联标注") }
            .Concat(project?.Tracks.Select(t=>new TrackChoice(t.Id,t.Name??"未命名轨迹"))??[]).ToArray();
        TrackCombo.SelectedIndex=0;
        string Common(Func<MapMarkerBase,string?> get) => markers.Select(get).Distinct().Count()==1 ? get(markers[0])??"" : "";
        NameBox.Text=Common(m=>m.Name);
        DescriptionBox.Text=Common(m=>m.Description);
        CustomTypeBox.Text=Common(m=>m.CustomTypeName);
        if(markers.Select(m=>m.Type).Distinct().Count()==1)TypeCombo.SelectedValue=markers[0].Type;
        NameBox.TextChanged+=(_,_)=>nameChanged=true;
        DescriptionBox.TextChanged+=(_,_)=>descriptionChanged=true;
        CustomTypeBox.TextChanged+=(_,_)=>{typeChanged=true;TypeCombo.SelectedValue=WaypointType.Custom;};
        TypeCombo.SelectionChanged+=(_,_)=>typeChanged=true;
        Identity.SelectionChanged+=(_,_)=>TrackCombo.IsEnabled=Identity.SelectedIndex!=1;
    }
    private bool nameChanged,descriptionChanged,typeChanged;
    private void ConfirmClicked(object sender,RoutedEventArgs e)
    {
        var guide=Identity.SelectedIndex==1;
        var track=!guide && TrackCombo.SelectedIndex>0;
        if(!nameChanged&&!descriptionChanged&&!typeChanged&&Identity.SelectedIndex==0&&!track)
        {MessageBox.Show(this,"请先修改需要统一的字段。");return;}
        var type=TypeCombo.SelectedValue is WaypointType t?t:WaypointType.Normal;
        if(typeChanged && type==WaypointType.Custom && string.IsNullOrWhiteSpace(CustomTypeBox.Text))
        {MessageBox.Show(this,"请填写自定义类型名称。");return;}
        if(guide && _project?.MainGuideTrack==null){MessageBox.Show(this,"请先设置主攻略轨迹。");return;}
        Result=new(nameChanged,NameBox.Text.Trim(),descriptionChanged,DescriptionBox.Text.Trim(),
            typeChanged,type,CustomTypeBox.Text.Trim(),Identity.SelectedIndex!=0,guide,track,(TrackCombo.SelectedItem as TrackChoice)?.Id);
        DialogResult=true;
    }
    private sealed record TypeChoice(WaypointType Code, string Name);
    private sealed record TrackChoice(Guid? Id, string Name);
}
