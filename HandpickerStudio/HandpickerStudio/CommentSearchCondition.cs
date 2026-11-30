using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace HandpickerStudio;

internal sealed class CommentSearchCondition(Action textEdited) : INotifyPropertyChanged
{
    private string text = "";
    public string? AppliedTerm { get; private set; }
    public bool IsApplied => AppliedTerm is not null;
    public bool CanToggle => IsApplied || !string.IsNullOrWhiteSpace(Text);
    public bool HasPendingEdit => IsApplied && !string.Equals(AppliedTerm, Text.Trim(), StringComparison.Ordinal);

    public string Text
    {
        get => text;
        set
        {
            string singleLine = value.ReplaceLineEndings(" ");
            if (text == singleLine)
                return;
            text = singleLine;
            Changed();
            Changed(nameof(CanToggle));
            Changed(nameof(HasPendingEdit));
            textEdited();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Toggle() => SetTerm(IsApplied ? null : Text.Trim());

    public void Commit() => SetTerm(Text.Trim());

    public void Clear()
    {
        SetTerm(null);
        Text = "";
    }

    private void SetTerm(string? term)
    {
        AppliedTerm = string.IsNullOrEmpty(term) ? null : term;
        Changed(nameof(IsApplied));
        Changed(nameof(CanToggle));
        Changed(nameof(HasPendingEdit));
    }

    private void Changed([CallerMemberName] string? property = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
