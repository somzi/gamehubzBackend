namespace GameHubz.Logic.Interfaces
{
    public interface IUserRepository : IRepository<UserEntity>
    {
        Task<NotificationSourcePageDto> GetNotificationSources(Guid userId, string kind, int page, string? search);

        Task<List<MutedNotificationRecipient>> GetMutedNotificationRecipients(NotificationScope scope, List<Guid> userIds, List<string> pushTokens, List<string> discordUserIds);

        /// <summary>The muted recipients of each notification of a batch, in its order, from one preference read.</summary>
        Task<List<List<MutedNotificationRecipient>>> GetMutedNotificationRecipientsBatch(IReadOnlyList<MutedRecipientsQuery> items);

        Task<UserEntity?> GetByIdForEdit(Guid userId);

        Task<UserEntity?> GetByForgotPasswordToken(Guid getByForgotPasswordToken);

        Task<UserEntity?> GetByVerifyEmailToken(Guid verifyEmailToken);

        Task<UserEmailAndId?> GetIdByEmail(string email);

        Task<bool> AnyByEmail(string email);

        Task<UserEntity?> ShallowGetByEmail(string email);

        Task<UserEntity?> GetByEmail(string email);

        Task<UserEntity?> GetUserByObjectId(string objectId);

        Task<UserRoleEntity?> GetUserRole(Guid userId);

        Task<IEnumerable<UserEntity>> GetUsers(IList<FilterItem> filterItems, IList<SortItem> sortItems, int pageIndex, int pageSize);

        Task<List<LookupResponse>> GetUsersByIds(List<Guid> ids);

        Task<UserEntity?> GetByIdWithRefreshTokens(Guid userId);

        Task<List<LookupResponse>> GetUserLookups();

        bool IsEmailUnique(UserEntity entity, string email);

        bool IsObjectIdUnique(UserEntity entity, string? objectId);

        Task<UserEntity?> GetWithSocials(Guid id);

        Task<UserEntity> GetWithSocialsAndStats(Guid id);

        Task<UserEntity?> GetByOtpAndMail(ResetPasswordOtpRequestDto resetPasswordRequestDto);

        Task ClearPushTokenAsync(string pushToken);

        /// <summary>
        /// Hands the device to this account: the token leaves every other account that held it.
        /// False when there is no such active account.
        /// </summary>
        Task<bool> SetPushTokenAsync(Guid userId, string? pushToken);

        /// <summary>Drops the account's token, or only this one: another phone may have registered since.</summary>
        Task ReleasePushTokenAsync(Guid userId, string? onlyToken = null);

        /// <summary>False when there is no such active account.</summary>
        Task<bool> SetLanguageAsync(Guid userId, string? language);

        /// <summary>
        /// Held until the current transaction ends, so two sign-ups with one address can't both pass the
        /// uniqueness check. The column has no unique index.
        /// </summary>
        Task LockEmailAsync(string email);

        Task<List<string>> GetPushTokensByUserIds(List<Guid> userIds);

        /// <summary>Every requested user as a push recipient (token, language, id) — tokenless users included, for the inbox.</summary>
        Task<List<PushRecipient>> GetPushRecipientsByUserIds(List<Guid> userIds);

        Task<UserEntity?> GetByDiscordUserId(string discordUserId);

        Task<List<UserNotificationTarget>> GetNotificationTargetsByUserIds(List<Guid> userIds);
    }
}