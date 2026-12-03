using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dsh.RemoteHost;

namespace Dsh.Gui.ViewModels;

/** “选择远端目录”对话框状态: 经 IWorkspaceFiles 逐层浏览远端目录树, 选定即回填路径。 */
public sealed partial class RemoteFolderPickerViewModel(IWorkspaceFiles files) : ObservableObject
{
    private string? _parent;

    public ObservableCollection<RemoteDirectoryEntry> Directories { get; } = [];

    [ObservableProperty]
    private string _path = "";

    [ObservableProperty]
    private string? _status;

    [ObservableProperty]
    private bool _busy;

    public string? Result { get; private set; }

    public event Action? Accepted;

    public event Action? Cancelled;

    public async Task NavigateAsync(string? target)
    {
        if (Busy)
            return;
        Busy = true;
        Status = null;
        var start = string.IsNullOrWhiteSpace(target) ? RemotePaths.Home : target;
        var failure = await TryLoadAsync(start);
        // 会话记录的目录可能不在这台机器上(例如跨平台的残留路径): 退回家目录让用户自己往下走。
        if (failure is not null && start != RemotePaths.Home)
        {
            Status = failure;
            failure = await TryLoadAsync(RemotePaths.Home);
        }
        if (failure is not null)
            Status = failure;
        Busy = false;
    }

    /** 加载一层目录; 失败时返回错误文本, 成功返回 null。 */
    private async Task<string?> TryLoadAsync(string target)
    {
        try
        {
            var listing = await files.ListDirectoryAsync(target);
            _parent = listing.Parent;
            Path = listing.Path;
            Directories.Clear();
            foreach (var entry in listing.Entries.Where(item => item.IsDirectory))
                Directories.Add(entry);
            return null;
        }
        catch (Exception error)
        {
            return error.Message;
        }
    }

    [RelayCommand]
    private Task GoAsync() => NavigateAsync(Path);

    [RelayCommand]
    private Task RefreshAsync() => NavigateAsync(Path);

    [RelayCommand]
    private Task UpAsync() => NavigateAsync(_parent ?? Path);

    [RelayCommand]
    private Task OpenAsync(RemoteDirectoryEntry entry) => NavigateAsync(entry.Path);

    [RelayCommand]
    private void Accept()
    {
        Result = Path;
        Accepted?.Invoke();
    }

    [RelayCommand]
    private void Cancel() => Cancelled?.Invoke();
}

