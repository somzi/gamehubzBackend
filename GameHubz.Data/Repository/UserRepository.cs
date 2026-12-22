using GameHubz.Common;
using GameHubz.Common.Interfaces;
using GameHubz.Common.Models;
using GameHubz.Data.Base;
using GameHubz.Data.Context;
using GameHubz.Data.Extensions;
using GameHubz.DataModels.Domain;
using GameHubz.DataModels.Models;
using GameHubz.Logic.Interfaces;
using GameHubz.Logic.Utility;
using Microsoft.EntityFrameworkCore;

namespace GameHubz.Data.Repository
{
    public partial class UserRepository : BaseRepository<ApplicationContext, UserEntity>, IUserRepository
    {
        public UserRepository(ApplicationContext context, DateTimeProvider dateTimeProvider, IFilterExpressionBuilder filterExpressionBuilder, ISortStringBuilder sortStringBuilder, ILocalizationService localizationService) : base(context, dateTimeProvider, filterExpressionBuilder, sortStringBuilder, localizationService)
        {
        }

        public async Task<UserEntity?> GetByIdWithRefreshTokens(Guid userId)
        {
            return await this.BaseDbSet()
                .Include(x => x.UserRole)
                .Include(x => x.RefreshTokens)
                .Where(x => x.Id == userId)
                .SingleOrDefaultAsync();
        }

        public async Task<UserEmailAndId?> GetIdByEmail(string email)
        {
            var normalized = email.ToLower();
            return await this.BaseDbSet()
                .Select(x => new UserEmailAndId(x.Id, x.Email))
                .Where(x => x.Email.ToLower() == normalized)
                .FirstOrDefaultAsync();
        }

        public async Task<bool> AnyByEmail(string email)
        {
            // Postgres = is case-sensitive; lower both sides so "User@x.com" and "user@x.com" collide.
            var normalized = email.ToLower();
            return await this.BaseDbSet()
                .Where(x => x.Email.ToLower() == normalized && x.IsActive)
                .AnyAsync();
        }

        public async Task<UserEntity?> GetByEmail(string email)
        {
            // First, not Single: a double tap on "register" could once create two accounts, and Single
            // then answered every login with a 500. The older one is the account, always.
            var normalized = email.ToLower();
            return await this.BaseDbSet()
                .Include(x => x.UserRole)
                .Where(x => x.Email.ToLower() == normalized && x.IsDeleted == false && x.IsActive == true)
                .OrderBy(x => x.CreatedOn).ThenBy(x => x.Id)
                .FirstOrDefaultAsync();
        }

        public async Task<UserEntity?> ShallowGetByEmail(string email)
        {
            var normalized = email.ToLower();
            // The address of a deleted (deactivated) account can be registered again, so there can be
            // several rows; the active one is meant.
            return await this.BaseDbSet()
                .Where(x => x.Email.ToLower() == normalized)
                .OrderByDescending(x => x.IsActive).ThenBy(x => x.CreatedOn).ThenBy(x => x.Id)
                .FirstOrDefaultAsync();
        }

        public async Task<UserEntity?> GetByForgotPasswordToken(Guid forgotPasswordToken)
        {
            return await this.BaseDbSet()
                .Where(x => x.ForgotPasswordToken == forgotPasswordToken)
                .SingleOrDefaultAsync();
        }

        public async Task<UserEntity?> GetByVerifyEmailToken(Guid verifyEmailToken)
        {
            return await this.BaseDbSet()
                .Where(x => x.VerifyEmailToken == verifyEmailToken)
                .SingleOrDefaultAsync();
        }

        public async Task<UserEntity?> GetByIdForEdit(Guid userId)
        {
            return await this.DbSetForSingle()
                .Where(x => x.Id == userId)
                .SingleOrDefaultAsync();
        }

        public Task<UserEntity?> GetUserByObjectId(string objectId)
        {
            return this.BaseDbSet()
                .Include(x => x.UserRole)
                .Where(x => x.ObjectId == objectId)
                .FirstOrDefaultAsync();
        }

        public Task<UserRoleEntity?> GetUserRole(Guid userId)
        {
            return this.BaseDbSet()
                .Include(x => x.UserRole)
                .Where(x => x.Id == userId)
                .Select(x => x.UserRole)
                .FirstOrDefaultAsync();
        }

        public async Task<IEnumerable<UserEntity>> GetUsers(IList<FilterItem> filterItems, IList<SortItem> sortItems, int pageIndex, int pageSize)
        {
            IFilterCompiled<UserEntity> filterCompiled = this.FilterExpressionBuilder.CompileFilter<UserEntity>(filterItems);
            var sortString = this.SortStringBuilder.CreateSortString(sortItems);

            IQueryable<UserEntity> users = this.DbSetForList();

            return await users
                 .Where(filterCompiled.Expression)
                 .OrderByConditional(sortString)
                 .Include(x => x.UserRole)
                 .Skip(pageIndex * pageSize)
                 .Take(pageSize)
                 .ToListAsync();
        }

        public async Task<List<LookupResponse>> GetUserLookups()
        {
            return await this.BaseDbSet()
                 .Select(x => new LookupResponse()
                 {
                     Id = x.Id!.Value,
                     DisplayText = $"{x.FirstName} {x.LastName}",
                 })
                 .ToListAsync();
        }

        public async Task<List<LookupResponse>> GetUsersByIds(List<Guid> ids)
        {
            return await this.DbSetForList()
                .Where(x => ids.Contains(x.Id!.Value))
                .Select(x => new LookupResponse(
                    x.Id!.Value,
                    $"{x.FirstName} {x.LastName}")
                ).ToListAsync();
        }

        public bool IsEmailUnique(UserEntity entity, string email)
        {
            if (string.IsNullOrWhiteSpace(email))
            {
                return true;
            }

            var normalized = email.ToLower();
            return entity.IsNew
                ? !this.BaseDbSet().Any(x => x.Email.ToLower() == normalized && x.IsActive)
                : !this.BaseDbSet().Any(x => x.Id != entity.Id && x.Email.ToLower() == normalized && x.IsActive);
        }

        public bool IsObjectIdUnique(UserEntity entity, string? objectId)
        {
            if (string.IsNullOrWhiteSpace(objectId))
            {
                return true;
            }

            return entity.IsNew
                ? !this.BaseDbSet().Any(x => x.ObjectId == objectId)
                : !this.BaseDbSet().Any(x => x.Id != entity.Id && x.ObjectId == objectId);
        }

        protected override IQueryable<UserEntity> DbSetForSingleAndList()
        {
            return base.DbSetForSingleAndList()
                .Include(x => x.UserRole);
        }

        public async Task<UserEntity?> GetWithSocials(Guid id)
        {
            return await this.BaseDbSet()
                .Include(x => x.UserSocials)
                .Where(x => x.Id == id)
                .SingleOrDefaultAsync();
        }

        public async Task<UserEntity> GetWithSocialsAndStats(Guid id)
        {
            return await this.BaseDbSet()
                .Include(x => x.UserSocials)
                .Where(x => x.Id == id)
                .SingleAsync();
        }

        public async Task<UserEntity?> GetByOtpAndMail(ResetPasswordOtpRequestDto resetPasswordRequestDto)
        {
            return await this.BaseDbSet()
                .Where(x => x.ForgotPasswordOtp == resetPasswordRequestDto.OtpCode && x.Email.ToLower() == resetPasswordRequestDto.Email.ToLower())
                .SingleOrDefaultAsync();
        }

        public async Task ClearPushTokenAsync(string pushToken)
        {
            await this.BaseDbSet()
                .Where(x => x.PushToken == pushToken)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.PushToken, (string?)null));
        }

        public async Task<bool> SetPushTokenAsync(Guid userId, string? pushToken)
        {
            if (pushToken != null)
            {
                await this.BaseDbSet()
                    .Where(x => x.PushToken == pushToken && x.Id != userId)
                    .ExecuteUpdateAsync(s => s.SetProperty(u => u.PushToken, (string?)null));
            }

            return await this.BaseDbSet()
                .Where(x => x.Id == userId && x.IsActive)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.PushToken, pushToken)) == 1;
        }

        public Task ReleasePushTokenAsync(Guid userId, string? onlyToken = null) =>
            this.BaseDbSet()
                .Where(x => x.Id == userId && (onlyToken == null || x.PushToken == onlyToken))
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.PushToken, (string?)null));

        public async Task<bool> SetLanguageAsync(Guid userId, string? language) =>
            await this.BaseDbSet()
                .Where(x => x.Id == userId && x.IsActive)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.Language, language)) == 1;

        public async Task LockEmailAsync(string email)
        {
            if (this.ContextBase.Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL")
            {
                string key = $"user-email:{email.ToLowerInvariant()}";
                await this.ContextBase.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))");
            }
        }

        // The app writes these two on their own (above), at the same moment as a login or a profile
        // edit. A save of the whole row must not put back the values it happened to read earlier.
        public override async Task UpdateEntity(BaseEntity entity, IUserContextReader userContextReader)
        {
            await base.UpdateEntity(entity, userContextReader);

            var entry = this.ContextBase.Entry((UserEntity)entity);
            entry.Property(x => x.PushToken).IsModified = false;
            entry.Property(x => x.Language).IsModified = false;
        }

        public async Task<List<string>> GetPushTokensByUserIds(List<Guid> userIds)
        {
            return await this.BaseDbSet()
                .Where(x => userIds.Contains(x.Id!.Value) && x.PushToken != null)
                .Select(x => x.PushToken!)
                .ToListAsync();
        }

        // Every requested user, carrying their language so the push is written in the RECIPIENT's
        // language rather than the caller's, and their id so it lands in their inbox. Users without a
        // token still come back: no push for them, but the inbox is the one place they will see it.
        public async Task<List<PushRecipient>> GetPushRecipientsByUserIds(List<Guid> userIds)
        {
            var rows = await this.BaseDbSet()
                .Where(x => userIds.Contains(x.Id!.Value))
                .Select(x => new { Id = x.Id!.Value, x.PushToken, x.Language })
                .ToListAsync();

            return rows.Select(r => PushRecipient.ForUser(r.Id, r.PushToken, r.Language)).ToList();
        }

        public async Task<UserEntity?> GetByDiscordUserId(string discordUserId)
        {
            return await this.BaseDbSet()
                .Where(x => x.DiscordUserId == discordUserId)
                .FirstOrDefaultAsync();
        }

        // Both notification channels in one query: push token (primary) + linked Discord account
        // (additive bot DM). Users with neither still come back — the inbox needs no channel.
        public async Task<List<UserNotificationTarget>> GetNotificationTargetsByUserIds(List<Guid> userIds)
        {
            return await this.BaseDbSet()
                .Where(x => userIds.Contains(x.Id!.Value))
                .Select(x => new UserNotificationTarget
                {
                    UserId = x.Id!.Value,
                    PushToken = x.PushToken,
                    Language = x.Language,
                    DiscordUserId = x.DiscordUserId,
                    DiscordDmEnabled = x.DiscordDmEnabled,
                })
                .ToListAsync();
        }
    }
}