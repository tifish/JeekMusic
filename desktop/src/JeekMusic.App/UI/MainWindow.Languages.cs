using Avalonia.Controls;
using JeekMusic.Library;

namespace JeekMusic.UI;

public partial class MainWindow
{
    void AddLanguageFilterActions(MenuFlyout menu)
    {
        var service=_app.SingingLanguages;
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header=service.StatusText,IsEnabled=false });
        var start=new MenuItem { Header=L.T("识别整个曲库的演唱语言…"),Name="AnalyzeSingingLanguages",
            IsEnabled=!service.Busy && _app.Library.Snapshot.Tracks.Count>0 };
        start.Click+=async(_,_)=>await BeginSingingLanguages(_app.Library.Snapshot.Tracks.ToArray());
        menu.Items.Add(start);
        if(service.Busy) {
            var cancel=new MenuItem { Header=L.T("取消语种识别"),Name="CancelSingingLanguages" };
            cancel.Click+=(_,_)=>service.Cancel(); menu.Items.Add(cancel);
        }
    }
    async Task BeginSingingLanguages(IReadOnlyList<Track> tracks,bool force=false)
    {
        if(tracks.Count==0) return;
        var confirmed=false;
        if(!_app.SingingLanguages.ModelReady) {
            confirmed=await Dialogs.Confirm(this,L.T("识别演唱语言"),
                L.T("首次使用需下载约 78 MB 的本地识别模型。音频不会上传；按音频取样识别，可能存在误判，可右键手工纠正。是否下载并开始？"));
            if(!confirmed) return;
        }
        try { _app.SingingLanguages.Start(tracks,confirmed,force); _vm.ShowToast(_app.SingingLanguages.StatusText); }
        catch(Exception) { await Dialogs.Info(this,L.T("识别演唱语言"),L.T("无法开始识别，请检查模型、文件可用性或当前任务状态。")); }
    }
}
