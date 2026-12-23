namespace Expzip.Flows;

/// <summary>
/// 流れ (<see cref="ExtractFlow"/> など) が画面に頼むこと。画面はダイアログで、テストは偽物で応える。
/// </summary>
internal interface IUserPrompts
{
    /// <summary>文を出して、ボタンを選んでもらう。</summary>
    /// <param name="message">文。</param>
    /// <param name="buttons">出すボタン。</param>
    /// <param name="icon">添える印。</param>
    /// <param name="defaultAnswer">初めに選ばれているボタン。<see cref="PromptAnswer.None"/> なら画面の既定。</param>
    /// <returns>選ばれたボタン。</returns>
    PromptAnswer Ask(string message, PromptButtons buttons, PromptIcon icon, PromptAnswer defaultAnswer = PromptAnswer.None);

    /// <summary>フォルダーを選んでもらう。</summary>
    /// <param name="title">選ぶ画面の題。</param>
    /// <returns>選ばれたフォルダー。取り消されたら <see langword="null"/>。</returns>
    string? ChooseFolder(string title);
}

/// <summary><see cref="IUserPrompts.Ask"/> で出すボタン。</summary>
internal enum PromptButtons
{
    /// <summary>OK だけ。</summary>
    Ok,

    /// <summary>はい、いいえ。</summary>
    YesNo,

    /// <summary>はい、いいえ、キャンセル。</summary>
    YesNoCancel,
}

/// <summary><see cref="IUserPrompts.Ask"/> で添える印。</summary>
internal enum PromptIcon
{
    /// <summary>知らせ。</summary>
    Information,

    /// <summary>問い。</summary>
    Question,

    /// <summary>注意。</summary>
    Warning,
}

/// <summary><see cref="IUserPrompts.Ask"/> で選ばれたボタン。</summary>
internal enum PromptAnswer
{
    /// <summary>どれも選ばれていない。初めに選ぶボタンとしては、画面の既定。</summary>
    None,

    /// <summary>OK。</summary>
    Ok,

    /// <summary>はい。</summary>
    Yes,

    /// <summary>いいえ。</summary>
    No,

    /// <summary>キャンセル。</summary>
    Cancel,
}
