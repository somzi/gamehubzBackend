using Azure.Core;
using FluentValidation;
using GameHubz.Common.Consts;
using GameHubz.DataModels.Api;
using GameHubz.DataModels.Consts;
using GameHubz.DataModels.Catalog;
using GameHubz.Logic.Crypto;
using GameHubz.Logic.Exceptions;
using GameHubz.Logic.Queuing.Queues;
using Microsoft.Extensions.Configuration;
using System.Net.Mail;

namespace GameHubz.Logic.Services
{
    public class UserService : AppBaseServiceGeneric<UserEntity, UserDto, UserPost, UserEdit>
    {
        private readonly IConfiguration configuration;
        private readonly AnonymousUserContextReader anonymousUserContextReader;
        private readonly DateTimeProvider dateTimeProvider;
        private readonly IPasswordHasher passwordHasher;
        private const int VerifyEmailTokenExpireHours = 48;
        private readonly EmailQueue emailQueue;
        private readonly TournamentService tournamentService;
        private readonly ICacheService cacheService;

        public UserService(
            IUnitOfWorkFactory factory,
            IMapper mapper,
            IValidator<UserEntity> validator,
            ILocalizationService localizationService,
            IConfiguration configuration,
            SearchService searchService,
            IUserContextReader userContextReader,
            ServiceFunctions serviceFunctions,
            AnonymousUserContextReader anonymousUserContextReader,
            DateTimeProvider dateTimeProvider,
            IPasswordHasher pbkdf2Hasher,
            EmailQueue emailQueue,
            TournamentService tournamentService,
            ICacheService cacheService)
            : base(
                  factory.CreateAppUnitOfWork(),
                  userContextReader,
                  localizationService,
                  searchService,
                  validator,
                  mapper,
                  serviceFunctions)
        {
            this.configuration = configuration;
            this.anonymousUserContextReader = anonymousUserContextReader;
            this.dateTimeProvider = dateTimeProvider;
            this.passwordHasher = pbkdf2Hasher;
            this.emailQueue = emailQueue;
            this.tournamentService = tournamentService;
            this.cacheService = cacheService;
        }

        public async Task AddUpdateUserAnonymously(UserEntity userEntity)
        {
            this.Validator.ValidateAndThrow(userEntity);

            await this.AppUnitOfWork.UserRepository.AddUpdateEntity(
                userEntity,
                this.anonymousUserContextReader);

            await this.SaveAsync();
        }

        public Task<List<LookupResponse>> GetUserLookup()
        {
            return this.AppUnitOfWork.UserRepository.GetUserLookups();
        }

        public Task<List<LookupResponse>> GetUserRoleLookups()
        {
            return this.AppUnitOfWork.UserRoleRepository.GetUserRoleLookups();
        }

        public Task<UserEntity?> GetUserEdit(Guid id)
        {
            return this.AppUnitOfWork.UserRepository.GetByIdForEdit(id);
        }

        public Task<UserEntity?> GetUserByTokenUserInfo(TokenUserInfo tokenUserInfo)
        {
            return this.AppUnitOfWork.UserRepository.GetById(tokenUserInfo.UserId);
        }

        public async Task UpdatePushToken(Guid userId, string? pushToken)
        {
            // A phone belongs to whoever is signed in on it now. The account that used it before must
            // let go of the token, or its private notifications keep arriving on someone else's screen.
            if (string.IsNullOrWhiteSpace(pushToken)) pushToken = null;

            if (!await this.AppUnitOfWork.UserRepository.SetPushTokenAsync(userId, pushToken))
                throw new EntityNotFoundException("User", "UserEntity", this.LocalizationService);
        }

        /// <summary>
        /// Signing out on a phone: its notifications stop. Only for the token of that phone, since the
        /// player may have signed in on another one in the meantime.
        /// </summary>
        public async Task ReleasePushToken(Guid userId, string? pushToken)
        {
            if (string.IsNullOrWhiteSpace(pushToken)) return;

            await this.AppUnitOfWork.UserRepository.ReleasePushTokenAsync(userId, pushToken);
        }

        /// <summary>
        /// Stores the language this user reads the app in. Only supported codes are persisted:
        /// an unknown tag would silently fall back to English on every push anyway, and keeping
        /// it out of the column means the value can be trusted wherever it is read.
        /// </summary>
        public async Task UpdateLanguage(Guid userId, string? language)
        {
            if (!await this.AppUnitOfWork.UserRepository.SetLanguageAsync(userId, Languages.ToSupported(language)))
                throw new EntityNotFoundException("User", "UserEntity", this.LocalizationService);
        }

        protected override IRepository<UserEntity> GetRepository()
        {
            return this.AppUnitOfWork.UserRepository;
        }

        public async Task RegisterUser(RegisterUserPostDto registerUserPostDto)
        {
            // Canonicalize before the uniqueness check so all future lookups see the same value.
            registerUserPostDto.Email = (registerUserPostDto.Email ?? string.Empty).Trim().ToLowerInvariant();

            // Checked and saved under one lock per address: two sign-ups at once (a double tap, a retried
            // request) both passed the check, and an address with two accounts could not log in at all.
            await this.AppUnitOfWork.ExecuteInTransactionAsync(async () =>
            {
                await this.AppUnitOfWork.UserRepository.LockEmailAsync(registerUserPostDto.Email);
                await CreateRegisteredUser(registerUserPostDto);
                return true;
            });
        }

        private async Task CreateRegisteredUser(RegisterUserPostDto registerUserPostDto)
        {
            if (await this.AppUnitOfWork.UserRepository.AnyByEmail(registerUserPostDto.Email))
            {
                throw new UserAlreadyExistsException(this.LocalizationService);
            }

            UserEntity user = this.Mapper.Map<UserEntity>(registerUserPostDto);

            // Country (optional at registration) dictates region when provided.
            ApplyCountry(user, registerUserPostDto.Country);

            ValidateEmailField(user, this.LocalizationService);

            if (string.IsNullOrEmpty(user.Password))
            {
                throw new EmptyPasswordException(this.LocalizationService);
            }

            // The registering client already sends its language on this request.
            user.Language = Languages.ToSupported(this.LocalizationService.CurrentLanguage);

            user.PasswordNonce = NonceGenerator.GetNew();
            user.Password = this.HashPassword(user.Password, user.PasswordNonce);
            user.UserRoleId = Guid.Parse("6AB87F80-2DE2-4F95-BCE5-7B86F38E426F");
            user.IsVerified = true;

            //GenerateVerifyEmailToken(user);

            await this.AddUpdateUserAnonymously(user);

            //await this.SendVerificationEmail(user);
        }

        public async Task ResendVerificationEmail(ResendVerificationRequestDto resendVerificationRequestDto)
        {
            resendVerificationRequestDto.Email = (resendVerificationRequestDto.Email ?? string.Empty).Trim().ToLowerInvariant();

            UserEntity? user = await this.AppUnitOfWork.UserRepository.ShallowGetByEmail(resendVerificationRequestDto.Email);

            if (user == null)
            {
                throw new EntityNotFoundException("Resend verification email", "UserEntity", this.LocalizationService);
            }

            if (user.IsVerified)
            {
                throw new UserIsAlreadyVerifiedException(this.LocalizationService);
            }

            GenerateVerifyEmailToken(user);

            await this.AddUpdateUserAnonymously(user);

            await this.SendVerificationEmail(user);
        }

        public async Task VerifyEmail(Guid verifyEmailToken)
        {
            UserEntity? user = await this.AppUnitOfWork.UserRepository.GetByVerifyEmailToken(verifyEmailToken);

            if (user == null)
            {
                throw new EntityNotFoundException("Verify Email Token", "UserEntity", this.LocalizationService);
            }

            if (user.VerifyEmailTokenExpires < this.dateTimeProvider.Now())
            {
                throw new InvalidVerifyEmailTokenException(this.LocalizationService);
            }

            MarkUserAsVerified(user);

            await this.AddUpdateUserAnonymously(user);
        }

        public async Task SendVerificationEmail(UserEntity userEntity)
        {
            string url = $"{configuration["BaseUrl"]}/api/Auth/verifyEmail";
            string message = $"{url}?verifyEmailToken={userEntity.VerifyEmailToken}";

            EmailQueueModel emailQueue = new()
            {
                To = userEntity.Email,
                Subject = this.LocalizationService.ForRecipient(userEntity.Language, "Email.VerifyEmail.Subject"),
                Message = message,
                IsMessageHtml = true
            };

            await this.emailQueue.Enqueue(emailQueue);
        }

        public async Task FollowHub(HubFollowRequest request)
        {
            // F107: always follow on behalf of the authenticated caller. A client-supplied UserId must
            // never be trusted here, otherwise any user could create hub memberships for other users.
            var userId = (await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull()).UserId;

            // A banned user must not be able to rejoin by hitting Follow directly. RequestJoin already
            // blocks banned users, but Follow bypassed the ban entirely — a banned member could just
            // re-follow and be back in the hub. Mirror the RequestJoin check here.
            var isBanned = await this.AppUnitOfWork.UserHubBanRepository.IsBanned(userId, request.HubId);
            if (isBanned)
            {
                throw new BusinessRuleException(this.LocalizationService["BusinessRule.YouAreBanned"]);
            }

            // Idempotency guard: a repeated Follow (double-tap, or a stale UI still showing "Follow")
            // must not insert a second UserHub row for the same user+hub. Duplicate active memberships
            // crash the member list on the client (duplicate keys) and inflate member counts. The other
            // membership paths (AddMember / RequestJoin / ApproveRequest) already guard the same way.
            var alreadyFollowing = await this.AppUnitOfWork.HubRepository.IsUserFollowingHub(userId, request.HubId);
            if (alreadyFollowing)
            {
                return;
            }

            var entity = new UserHubEntity
            {
                HubId = request.HubId,
                UserId = userId
            };

            await this.AppUnitOfWork.UserHubRepository.AddEntity(entity, UserContextReader);

            await this.SaveAsync();

            await cacheService.RemoveAsync($"user_hubs_list:{userId}");
        }

        public async Task<TournamentPagedResponse> GetTournamentsPaged(Guid id, UserTournamentRequest request)
        {
            return await this.tournamentService.GetTournamentPagedForUser(id, request);
        }

        protected override async Task BeforeSave(UserEntity entity, UserPost inputDto, bool isNew)
        {
            if (inputDto.Id.HasValue == false)
            {
                throw new NullReferenceException($"UserService.BeforeSave: {nameof(inputDto.Id)}");
            }

            await this.CheckPasswordField(entity, inputDto, isNew);

            ValidateEmailField(entity, this.LocalizationService);

            if ((await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull()).RoleEnum == UserRoleEnum.Admin)
            {
                MarkUserAsVerified(entity);

                return;
            }

            if (isNew)
            {
                GenerateVerifyEmailToken(entity);

                await this.SendVerificationEmail(entity);

                return;
            }

            UserEntity currentUser = await this.AppUnitOfWork.UserRepository.GetByIdOrThrowIfNull(inputDto.Id.Value);

            if (currentUser.Email != entity.Email)
            {
                GenerateVerifyEmailToken(entity);

                await this.SendVerificationEmail(entity);
            }
        }

        private void MarkUserAsVerified(UserEntity userEntity)
        {
            userEntity.IsVerified = true;
            userEntity.VerifyEmailToken = null;
            userEntity.VerifyEmailTokenExpires = null;
        }

        private void GenerateVerifyEmailToken(UserEntity userEntity)
        {
            userEntity.IsVerified = false;
            userEntity.VerifyEmailToken = Guid.NewGuid();
            userEntity.VerifyEmailTokenExpires = this.dateTimeProvider.Now().AddHours(VerifyEmailTokenExpireHours);
        }

        private async Task CheckPasswordField(UserEntity entity, UserPost userPost, bool isNew)
        {
            if (isNew)
            {
                if (string.IsNullOrEmpty(userPost.Password))
                {
                    throw new EmptyPasswordException(this.LocalizationService);
                }

                entity.PasswordNonce = NonceGenerator.GetNew();
                entity.Password = this.HashPassword(userPost.Password, entity.PasswordNonce);
            }
            else
            {
                if (string.IsNullOrEmpty(userPost.Password))
                {
                    // If no new password is sent in POST, set current password into entity

                    UserEntity user
                        = await this.AppUnitOfWork.UserRepository
                            .GetByIdOrThrowIfNull(userPost.Id!.Value);

                    entity.Password = user.Password;
                }
                else
                {
                    // entity exists but password was updated
                    // use same PasswordNonce
                    entity.Password = this.HashPassword(userPost.Password, entity.PasswordNonce);
                }
            }
        }

        private string HashPassword(string password, string salt)
        {
            return this.passwordHasher.HashPassword(password, salt);
        }

        private static void ValidateEmailField(UserEntity entity, ILocalizationService localization)
        {
            try
            {
                var emailAddress = new MailAddress(entity.Email);
            }
            catch (Exception)
            {
                throw new BusinessRuleException(localization["BusinessRule.InvalidEmailFormat"]);
            }
        }

        public async Task UpdateInfo(UserUpdateInfoRequest request)
        {
            // F103: a user may only edit their own profile. Derive the id from the authenticated token
            // and ignore any client-supplied UserId, otherwise any user could rename/modify any other
            // user's profile by passing the victim's id in the body.
            var caller = await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull();

            var user = await this.AppUnitOfWork.UserRepository.ShallowGetByIdOrThrowIfNull(caller.UserId);

            user.Nickname = request.Nickname;
            user.Username = request.Username;

            // Country is set-once-then-locked: applied only while the user has none.
            if (!string.IsNullOrWhiteSpace(request.Country))
            {
                if (string.IsNullOrWhiteSpace(user.Country))
                {
                    ApplyCountry(user, request.Country);
                }
                else if (!string.Equals(user.Country, request.Country, StringComparison.OrdinalIgnoreCase))
                {
                    // Already set to a different value — locked, reject the change.
                    throw new BusinessRuleException(this.LocalizationService["BusinessRule.CountryAlreadySet"]);
                }
            }

            await this.AppUnitOfWork.UserRepository.UpdateEntity(user, this.UserContextReader);

            await this.SaveAsync();

            await cacheService.RemoveAsync($"user_profile:{caller.UserId}");
        }

        /// <summary>
        /// Applies an optional ISO country code to a user: validates it against the catalog, stores
        /// the canonical code, and derives the user's Region from it (country dictates region).
        /// A null/empty code is a no-op (keeps the user's current country/region).
        /// </summary>
        private void ApplyCountry(UserEntity user, string? countryCode)
        {
            if (string.IsNullOrWhiteSpace(countryCode))
            {
                return;
            }

            var country = CountryCatalog.Get(countryCode)
                ?? throw new BusinessRuleException(string.Format(this.LocalizationService["BusinessRule.UnknownCountryCode"], countryCode));

            user.Country = country.Code;
            user.Region = country.Region;
        }

        public async Task DeleteAccount()
        {
            var user = await this.UserContextReader.GetTokenUserInfoFromContextThrowIfNull();

            var userEntity = await this.AppUnitOfWork.UserRepository.ShallowGetByIdOrThrowIfNull(user.UserId);

            userEntity.IsActive = false;

            await this.AppUnitOfWork.UserRepository.UpdateEntity(userEntity, this.UserContextReader);

            await this.SaveAsync();

            await this.AppUnitOfWork.UserRepository.ReleasePushTokenAsync(user.UserId);
        }
    }
}