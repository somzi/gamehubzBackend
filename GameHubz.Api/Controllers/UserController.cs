using AutoMapper;
using FirebirdSql.Data.Services;
using GameHubz.Common.Consts;
using GameHubz.Common.Interfaces;
using GameHubz.DataModels.Domain;
using GameHubz.DataModels.Models;
using GameHubz.Logic.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GameHubz.Api.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class UserController : BasicGenericController<UserService, UserEntity, UserDto, UserPost, UserEdit>
    {
        private readonly IMapper mapper;
        private readonly IUserContextReader userContextReader;
        private readonly TournamentService tournamentService;

        public UserController(
            UserService service,
            AppAuthorizationService appAuthorizationService,
            IMapper mapper,
            IUserContextReader userContextReader,
            TournamentService tournamentService)
            : base(service, appAuthorizationService)
        {
            this.mapper = mapper;
            this.userContextReader = userContextReader;
            this.tournamentService = tournamentService;
        }

        [HttpPost("push-token")]
        public async Task<IActionResult> UpdatePushToken([FromBody] UpdatePushTokenRequest request)
        {
            var tokenUserInfo = await this.userContextReader.GetTokenUserInfoFromContextThrowIfNull();

            await this.Service.UpdatePushToken(tokenUserInfo.UserId, request.Token);

            return Ok();
        }

        [HttpPost("push-token/release")]
        public async Task<IActionResult> ReleasePushToken([FromBody] UpdatePushTokenRequest request)
        {
            var tokenUserInfo = await this.userContextReader.GetTokenUserInfoFromContextThrowIfNull();

            await this.Service.ReleasePushToken(tokenUserInfo.UserId, request.Token);

            return Ok();
        }

        [HttpPost("language")]
        public async Task<IActionResult> UpdateLanguage([FromBody] UpdateLanguageRequest request)
        {
            var tokenUserInfo = await this.userContextReader.GetTokenUserInfoFromContextThrowIfNull();

            await this.Service.UpdateLanguage(tokenUserInfo.UserId, request.Language);

            return Ok();
        }

        [HttpGet("lookup")]
        public async Task<IEnumerable<LookupResponse>> GetUserLookup()
        {
            await this.AppAuthorizationService.CheckAuthorization(this.UserRolesRead());

            return await this.Service.GetUserLookup();
        }

        [HttpGet("userRolesLookup")]
        public async Task<IEnumerable<LookupResponse>> GetUserRoleLookup()
        {
            await this.AppAuthorizationService.CheckAuthorization(this.UserRolesRead());

            return await this.Service.GetUserRoleLookups();
        }

        [HttpGet("{id}/edit")]
        public async Task<UserEdit> GetUserEdit(Guid id)
        {
            await this.AppAuthorizationService.CheckAuthorization(this.UserRolesRead());

            var user = await this.Service.GetUserEdit(id);
            return this.mapper.Map<UserEdit>(user);
        }

        [HttpGet("loggedUserProfile")]
        public async Task<UserDto> GetLoggedUserProfile()
        {
            await this.AppAuthorizationService.CheckAuthorization(this.UserRolesRead());

            var tokenUserInfo = await this.userContextReader.GetTokenUserInfoFromContextThrowIfNull();

            var user = await this.Service.GetUserByTokenUserInfo(tokenUserInfo);

            return this.mapper.Map<UserDto>(user);
        }

        [HttpPost("follow")]
        public async Task<IActionResult> FollowHub([FromBody] HubFollowRequest request)
        {
            await this.Service.FollowHub(request);

            return Ok();
        }

        [HttpPost("update")]
        public async Task<IActionResult> UpdateInfo(Guid id, [FromBody] UserUpdateInfoRequest request)
        {
            await this.Service.UpdateInfo(request);

            return Ok();
        }

        [HttpGet("{id}/tournaments")]
        public async Task<IActionResult> GetByHubPaged([FromRoute] Guid id, [FromQuery] UserTournamentRequest request)
        {
            var result = await tournamentService.GetTournamentPagedForUser(id, request);

            return Ok(result);
        }

        /// <summary>
        /// v2 of the tournament feed. Same payload and paging as v1, plus tournaments waiting for a
        /// scheduled registration opening in the "available to join" tab — the client renders those
        /// with the opening time and no Join button. v1 stays byte-identical because a client that
        /// predates the feature would offer a Join the server refuses.
        /// </summary>
        [HttpGet("{id}/tournaments/v2")]
        public async Task<IActionResult> GetByHubPagedV2([FromRoute] Guid id, [FromQuery] UserTournamentRequest request)
        {
            var result = await tournamentService.GetTournamentPagedForUser(id, request, includeScheduled: true);

            return Ok(result);
        }

        protected override UserRoleEnum[]? UserRolesDelete()
        {
            return
            [
                UserRoleEnum.Admin
            ];
        }

        protected override UserRoleEnum[]? UserRolesRead()
        {
            return
            [
                UserRoleEnum.Admin
            ];
        }

        // F101: the inherited generic POST /api/User maps a UserPost straight onto the row identified
        // by its body Id (password + role included), with no ownership check. Restrict it to Admin so a
        // regular user can't update another user's row / reset their password. Self-service updates go
        // through the dedicated /update, /push-token and AuthController endpoints.
        protected override UserRoleEnum[]? UserRolesSave()
        {
            return
            [
                UserRoleEnum.Admin
            ];
        }
    }
}