using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;

namespace PGPMint.App.ViewModels;

public enum TargetTokenKind
{
    Literal,
    CharClass
}

public sealed partial class TargetTokenViewModel : ObservableObject
{
    private readonly Action _onChanged;

    public TargetTokenKind Kind { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayLabel))]
    [NotifyPropertyChangedFor(nameof(RawToken))]
    private string _baseToken;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayLabel))]
    [NotifyPropertyChangedFor(nameof(RepeatText))]
    [NotifyPropertyChangedFor(nameof(RawToken))]
    [NotifyPropertyChangedFor(nameof(CanDecrement))]
    private int _repeatCount;

    public bool IsCharClass => Kind == TargetTokenKind.CharClass;
    public Visibility StepperVisibility => IsCharClass ? Visibility.Visible : Visibility.Collapsed;
    public bool CanDecrement => IsCharClass && RepeatCount > 1;
    public string RepeatText => $"×{RepeatCount}";
    public string DisplayLabel => BaseToken;

    public string RawToken =>
        IsCharClass && RepeatCount > 1
            ? $"{BaseToken}{{{RepeatCount}}}"
            : BaseToken;

    public TargetTokenViewModel(TargetTokenKind kind, string baseToken, int repeatCount, Action onChanged)
    {
        Kind = kind;
        _baseToken = baseToken;
        _repeatCount = Math.Clamp(repeatCount, 1, 16);
        _onChanged = onChanged;
    }

    public void IncrementRepeat()
    {
        if (!IsCharClass || RepeatCount >= 16)
        {
            return;
        }

        RepeatCount++;
        _onChanged();
    }

    public void DecrementRepeat()
    {
        if (!IsCharClass || RepeatCount <= 1)
        {
            return;
        }

        RepeatCount--;
        _onChanged();
    }

    public static List<(TargetTokenKind Kind, string BaseToken, int RepeatCount)> Tokenize(string? raw)
    {
        var result = new List<(TargetTokenKind, string, int)>();
        if (string.IsNullOrEmpty(raw))
        {
            return result;
        }

        var literalBuf = new StringBuilder();
        int i = 0;
        while (i < raw.Length)
        {
            if (raw[i] == '[')
            {
                int closeBracket = raw.IndexOf(']', i + 1);
                if (closeBracket > i + 1)
                {
                    if (literalBuf.Length > 0)
                    {
                        result.Add((TargetTokenKind.Literal, literalBuf.ToString(), 1));
                        literalBuf.Clear();
                    }

                    string baseTok = raw[i..(closeBracket + 1)];
                    int repeat = 1;
                    int next = closeBracket + 1;

                    if (next < raw.Length && raw[next] == '{')
                    {
                        int closeBrace = raw.IndexOf('}', next + 1);
                        if (closeBrace > next + 1 &&
                            int.TryParse(raw[(next + 1)..closeBrace], out int parsedRepeat) &&
                            parsedRepeat >= 1 && parsedRepeat <= 16)
                        {
                            repeat = parsedRepeat;
                            next = closeBrace + 1;
                        }
                    }

                    result.Add((TargetTokenKind.CharClass, baseTok, repeat));
                    i = next;
                    continue;
                }
            }

            if (!char.IsWhiteSpace(raw[i]))
            {
                literalBuf.Append(raw[i]);
            }
            i++;
        }

        if (literalBuf.Length > 0)
        {
            result.Add((TargetTokenKind.Literal, literalBuf.ToString(), 1));
        }

        return result;
    }

    public static string Serialize(IEnumerable<TargetTokenViewModel> tokens)
    {
        var sb = new StringBuilder();
        foreach (TargetTokenViewModel token in tokens)
        {
            sb.Append(token.RawToken);
        }
        return sb.ToString();
    }
}
