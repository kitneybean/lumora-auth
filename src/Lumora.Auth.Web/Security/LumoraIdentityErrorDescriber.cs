using Microsoft.AspNetCore.Identity;

namespace Lumora.Auth.Web.Security;

/// <summary>Russian user-facing descriptions for ASP.NET Identity results.</summary>
public sealed class LumoraIdentityErrorDescriber : IdentityErrorDescriber
{
    public override IdentityError DefaultError() => Describe(nameof(DefaultError), "Не удалось выполнить операцию с аккаунтом.");
    public override IdentityError ConcurrencyFailure() => Describe(nameof(ConcurrencyFailure), "Данные аккаунта успели измениться. Обновите страницу и повторите попытку.");
    public override IdentityError PasswordMismatch() => Describe(nameof(PasswordMismatch), "Текущий пароль указан неверно.");
    public override IdentityError InvalidToken() => Describe(nameof(InvalidToken), "Ссылка или код недействительны либо устарели. Запросите новые.");
    public override IdentityError LoginAlreadyAssociated() => Describe(nameof(LoginAlreadyAssociated), "Этот внешний аккаунт уже связан с другим профилем.");
    public override IdentityError InvalidUserName(string? userName) => Describe(nameof(InvalidUserName), "Имя пользователя имеет недопустимый формат.");
    public override IdentityError InvalidEmail(string? email) => Describe(nameof(InvalidEmail), "Укажите корректный e-mail.");
    public override IdentityError DuplicateUserName(string? userName) => Describe(nameof(DuplicateUserName), "Это имя пользователя уже занято.");
    public override IdentityError DuplicateEmail(string? email) => Describe(nameof(DuplicateEmail), "Этот e-mail уже зарегистрирован.");
    public override IdentityError UserAlreadyHasPassword() => Describe(nameof(UserAlreadyHasPassword), "Для аккаунта уже задан пароль.");
    public override IdentityError UserLockoutNotEnabled() => Describe(nameof(UserLockoutNotEnabled), "Блокировка аккаунта при частых ошибках входа отключена.");
    public override IdentityError UserAlreadyInRole(string? role) => Describe(nameof(UserAlreadyInRole), "У пользователя уже есть эта роль.");
    public override IdentityError UserNotInRole(string? role) => Describe(nameof(UserNotInRole), "У пользователя нет этой роли.");
    public override IdentityError PasswordTooShort(int length) => Describe(nameof(PasswordTooShort), $"Пароль должен содержать не менее {length} символов.");
    public override IdentityError PasswordRequiresNonAlphanumeric() => Describe(nameof(PasswordRequiresNonAlphanumeric), "Добавьте в пароль специальный символ.");
    public override IdentityError PasswordRequiresDigit() => Describe(nameof(PasswordRequiresDigit), "Добавьте в пароль цифру.");
    public override IdentityError PasswordRequiresLower() => Describe(nameof(PasswordRequiresLower), "Добавьте в пароль строчную латинскую букву.");
    public override IdentityError PasswordRequiresUpper() => Describe(nameof(PasswordRequiresUpper), "Добавьте в пароль заглавную латинскую букву.");
    public override IdentityError PasswordRequiresUniqueChars(int uniqueChars) => Describe(nameof(PasswordRequiresUniqueChars), $"Пароль должен содержать не менее {uniqueChars} разных символов.");
    public override IdentityError RecoveryCodeRedemptionFailed() => Describe(nameof(RecoveryCodeRedemptionFailed), "Код восстановления недействителен или уже использован.");

    private static IdentityError Describe(string code, string description) => new() { Code = code, Description = description };
}
