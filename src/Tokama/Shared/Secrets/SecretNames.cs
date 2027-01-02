namespace Tokama.Shared.Secrets;

/// <summary>One name per stored secret: bytes protected under one name can't be read under another.</summary>
public static class SecretNames
{
    public const string ApiKey = "api-key";

    public const string MailPassword = "mail-password";

    public const string PushKey = "push-key";
}
