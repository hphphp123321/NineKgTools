using Microsoft.AspNetCore.Components;
using MudBlazor;

namespace NineKgTools.Components.Medias;

public partial class InfoEditor : ComponentBase
{
    [Parameter] public Dictionary<string, string> InfoDictionary { get; set; } = new();
    [Parameter] public EventCallback<Dictionary<string, string>> InfoDictionaryChanged { get; set; }
    [Parameter] public bool IsEditable { get; set; } = true;
    /// <summary>输入框里的内容变了，还没有点确认。页面据此判断有没有未保存的修改。</summary>
    [Parameter] public EventCallback InputChanged { get; set; }

    [Inject] private ISnackbar Snackbar { get; set; } = null!;

    private bool _isAddingNew;
    private string _newKey = string.Empty;
    private string _newValue = string.Empty;

    private string? _editingKey;
    private string _tempKey = string.Empty;
    private string _tempValue = string.Empty;

    // 取消编辑、保存之后或者换成了另一部作品，填了一半的内容不再有用。留着的话下次保存会写进去。
    protected override void OnParametersSet()
    {
        if (IsEditable) return;
        CancelEdit();
        CancelAddNew();
    }

    /// <summary>有填了一半、还没点确认的内容。</summary>
    public bool HasInput => (_isAddingNew && (_newKey.Length > 0 || _newValue.Length > 0)) ||
        (_editingKey is { } key && (_tempKey != key || _tempValue != InfoDictionary.GetValueOrDefault(key)));

    /// <summary>保存作品前把填了一半的内容收下。填得不对时返回 false，已经提示过原因。</summary>
    public async Task<bool> CommitAsync()
    {
        if (_editingKey is { } key && !await SaveEditAsync(key)) return false;
        if (!_isAddingNew) return true;
        if (_newKey.Length > 0 || _newValue.Length > 0) return await AddAsync();
        CancelAddNew();
        return true;
    }

    private void AddNewInfo()
    {
        _isAddingNew = true;
        _newKey = string.Empty;
        _newValue = string.Empty;
    }


    private Task ConfirmAddNew() => AddAsync();

    private async Task<bool> AddAsync()
    {
        if (string.IsNullOrWhiteSpace(_newKey) || string.IsNullOrWhiteSpace(_newValue))
        {
            Snackbar.Add("扩展信息的键和值都不能为空", Severity.Warning);
            return false;
        }

        if (InfoDictionary.ContainsKey(_newKey))
        {
            Snackbar.Add($"扩展信息里已经有“{_newKey}”", Severity.Warning);
            return false;
        }

        InfoDictionary[_newKey] = _newValue;
        await InfoDictionaryChanged.InvokeAsync(InfoDictionary);
        CancelAddNew();
        return true;
    }

    private void CancelAddNew()
    {
        _isAddingNew = false;
        _newKey = string.Empty;
        _newValue = string.Empty;
    }

    private void StartEdit(string key, string value)
    {
        _editingKey = key;
        _tempKey = key;
        _tempValue = value;
    }

    private Task SaveEdit(string originalKey) => SaveEditAsync(originalKey);

    private async Task<bool> SaveEditAsync(string originalKey)
    {
        if (string.IsNullOrWhiteSpace(_tempKey) || string.IsNullOrWhiteSpace(_tempValue))
        {
            Snackbar.Add("扩展信息的键和值都不能为空", Severity.Warning);
            return false;
        }

        // 如果键发生了变化，需要先删除原键，再添加新键
        if (_tempKey != originalKey)
        {
            if (InfoDictionary.ContainsKey(_tempKey))
            {
                Snackbar.Add($"扩展信息里已经有“{_tempKey}”", Severity.Warning);
                return false;
            }
            InfoDictionary.Remove(originalKey);
        }

        InfoDictionary[_tempKey] = _tempValue;
        await InfoDictionaryChanged.InvokeAsync(InfoDictionary);
        CancelEdit();
        return true;
    }

    private void CancelEdit()
    {
        _editingKey = null;
        _tempKey = string.Empty;
        _tempValue = string.Empty;
    }

    private async Task RemoveInfo(string key)
    {
        InfoDictionary.Remove(key);
        await InfoDictionaryChanged.InvokeAsync(InfoDictionary);
    }

    private string FormatDuration(int seconds)
    {
        if (seconds <= 0) return "未知";
        
        var timeSpan = TimeSpan.FromSeconds(seconds);
        
        if (timeSpan.TotalHours >= 1)
        {
            return $"{(int)timeSpan.TotalHours}小时{timeSpan.Minutes}分钟";
        }
        
        return $"{timeSpan.Minutes}分钟{timeSpan.Seconds}秒";
    }
}