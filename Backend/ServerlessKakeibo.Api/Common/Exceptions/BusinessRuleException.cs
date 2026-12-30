namespace ServerlessKakeibo.Api.Common.Exceptions;

/// <summary>
/// 業務ルールに反する入力の例外。メッセージはそのまま利用者に見せてよい
/// </summary>
/// <remarks>
/// InvalidOperationException はフレームワークも投げるため、メッセージに内部の情報が入ることがある。
/// 利用者に見せるメッセージは、この型で区別する。
/// 既存のコントローラーは InvalidOperationException を 400 にするので、それを継承する。
/// </remarks>
public class BusinessRuleException : InvalidOperationException
{
    public BusinessRuleException(string message)
        : base(message)
    {
    }
}
