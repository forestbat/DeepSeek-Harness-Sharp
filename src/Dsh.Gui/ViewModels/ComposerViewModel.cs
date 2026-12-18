using CommunityToolkit.Mvvm.ComponentModel;

namespace Dsh.Gui.ViewModels;

/** 输入胶囊的状态: 输入文本、权限/模型标签与提交条件; 具体动作由 MainViewModel 承担。 */
public sealed partial class ComposerViewModel : ObservableObject
{
    /** 没有设置推理强度时按钮上的占位文字: 它是显示文案, 不是档位 id, 不能当 reasoningEffort 发给宿主。 */
    public const string DefaultReasoningLabel = "推理";

    [ObservableProperty]
    private string _input = "";

    /** 输入框光标位置, 由视图回填; 补全只在光标处有未完成的 token 时才弹菜单。 */
    [ObservableProperty]
    private int _caretIndex;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _placeholder = "给智能体发消息";

    [ObservableProperty]
    private bool _canSubmit;

    [ObservableProperty]
    private string _modelLabel = "";

    [ObservableProperty]
    private string _reasoningLabel = DefaultReasoningLabel;

    /** 真正要发给宿主的推理强度: 占位文字「推理」表示没有选择, 返回 null 而不是把显示文案当档位 id。 */
    public string? SelectedReasoningEffort
        => string.Equals(ReasoningLabel, DefaultReasoningLabel, StringComparison.Ordinal) ? null : ReasoningLabel;

    [ObservableProperty]
    private bool _isAttachmentMenuOpen;

    [ObservableProperty]
    private bool _isModelMenuOpen;

    [ObservableProperty]
    private bool _isRefreshMenuOpen;

    public void CloseMenus()
    {
        IsAttachmentMenuOpen = false;
        IsModelMenuOpen = false;
        IsRefreshMenuOpen = false;
    }

    partial void OnInputChanged(string value)
    {
        // 文本被替换后旧光标可能越界; 只做收敛, 不动用户/视图回填的真实位置。
        if (CaretIndex > value.Length)
            CaretIndex = value.Length;
        CanSubmit = !IsBusy && value.Trim().Length > 0;
    }

    partial void OnIsBusyChanged(bool value) => CanSubmit = !value && Input.Trim().Length > 0;
}
