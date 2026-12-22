using System;
using System.Linq;
using System.Threading.Tasks;

using GameHubz.DataModels.Consts;
using GameHubz.DataModels.Domain;
using GameHubz.DataModels.Models;
using GameHubz.Logic.Exceptions;
using GameHubz.Logic.Services;
using GameHubz.Logic.Test.Bracket;
using GameHubz.Logic.Test.Factories;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace GameHubz.Logic.Test.Services;

/// <summary>
/// The account row is written from several requests at once: the app sends its push token and its
/// language together right after a login. Every one of them must survive, a phone must belong to one
/// account, and an address to one active account.
/// </summary>
[TestFixture(false)]
[TestFixture(true)]
internal sealed class AccountWriteTests(bool postgres) : PlayedMatchTestBase(postgres)
{
    private const string Phone = "ExponentPushToken[phone]";
    private const string OtherPhone = "ExponentPushToken[other-phone]";

    private static UserEntity User(BracketTestHarness h, Guid id)
    {
        using var context = h.ReadContext();
        return context.Set<UserEntity>().AsNoTracking().Single(x => x.Id == id);
    }

    private async Task<(BracketTestHarness H, Guid First, Guid Second)> TwoAccountsAsync()
    {
        var h = NewHarness();
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        await SeedUsersAsync(h, first, second);
        return (h, first, second);
    }

    [Test]
    public async Task PushToken_MovesToTheAccountSignedInOnThePhone()
    {
        var (h, first, second) = await TwoAccountsAsync();
        await h.NewUserServiceAsUser(first).UpdatePushToken(first, Phone);
        await h.NewUserServiceAsUser(second).UpdatePushToken(second, Phone);

        Assert.That((User(h, first).PushToken, User(h, second).PushToken), Is.EqualTo(((string?)null, Phone)));

        // Sending it again changes nothing, and clearing one's own token leaves the other account alone.
        await h.NewUserServiceAsUser(second).UpdatePushToken(second, Phone);
        await h.NewUserServiceAsUser(first).UpdatePushToken(first, null);
        Assert.That((User(h, first).PushToken, User(h, second).PushToken), Is.EqualTo(((string?)null, Phone)));
    }

    [Test]
    public async Task SigningOut_ReleasesOnlyTheTokenOfThatPhone()
    {
        var (h, first, second) = await TwoAccountsAsync();
        await h.NewUserServiceAsUser(first).UpdatePushToken(first, OtherPhone);
        await h.NewUserServiceAsUser(second).UpdatePushToken(second, Phone);

        // Signed out on the old phone while the account already lives on another one.
        await h.NewUserServiceAsUser(first).ReleasePushToken(first, Phone);
        Assert.That((User(h, first).PushToken, User(h, second).PushToken), Is.EqualTo((OtherPhone, Phone)));

        await h.NewUserServiceAsUser(first).ReleasePushToken(first, null);
        Assert.That(User(h, first).PushToken, Is.EqualTo(OtherPhone), "nothing to release");

        await h.NewUserServiceAsUser(first).ReleasePushToken(first, OtherPhone);
        Assert.That(User(h, first).PushToken, Is.Null);
    }

    [Test]
    public async Task DeletedAccount_LetsGoOfThePhone_AndCannotTakeItBack()
    {
        var (h, first, _) = await TwoAccountsAsync();
        await h.NewUserServiceAsUser(first).UpdatePushToken(first, Phone);

        await h.NewUserServiceAsUser(first).DeleteAccount();
        Assert.That((User(h, first).IsActive, User(h, first).PushToken), Is.EqualTo((false, (string?)null)));

        // Its access token stays valid for a while after the deletion.
        Assert.That(async () => await h.NewUserServiceAsUser(first).UpdatePushToken(first, Phone),
            Throws.TypeOf<EntityNotFoundException>());
        Assert.That(User(h, first).PushToken, Is.Null);
    }

    [Test]
    public async Task TokenAndLanguage_SentTogether_AreBothKept_AlsoNextToAProfileEdit()
    {
        var h = NewHarness();
        var ids = Enumerable.Range(0, 12).Select(_ => Guid.NewGuid()).ToArray();
        await SeedUsersAsync(h, ids);

        foreach (var id in ids)
        {
            Func<Task>[] writes =
            [
                () => h.NewUserServiceAsUser(id).UpdatePushToken(id, "ExponentPushToken[" + id + "]"),
                () => h.NewUserServiceAsUser(id).UpdateLanguage(id, "sr"),
                () => h.NewUserServiceAsUser(id).UpdateInfo(new UserUpdateInfoRequest { Username = "renamed", Nickname = "nick" }),
            ];
            // One SQLite connection serves one request at a time.
            if (UsesPostgres) await Task.WhenAll(writes.Select(w => Task.Run(w)));
            else foreach (var write in writes) await write();

            var user = User(h, id);
            Assert.That((user.PushToken, user.Language, user.Username),
                Is.EqualTo(("ExponentPushToken[" + id + "]", Languages.ToSupported("sr"), "renamed")));
        }
    }

    [Test]
    public async Task WholeRowSave_FromAnOldRead_KeepsTheTokenAndTheLanguage()
    {
        var (h, first, _) = await TwoAccountsAsync();
        await using var context = h.ReadContext();
        var work = new TestUnitOfWorkFactory(context, new LocalizationServiceFactory().CreateService()).CreateAppUnitOfWork();
        var stale = (await work.UserRepository.ShallowGetById(first))!;

        await h.NewUserServiceAsUser(first).UpdatePushToken(first, Phone);
        await h.NewUserServiceAsUser(first).UpdateLanguage(first, "sr");

        stale.Nickname = "changed";
        await work.UserRepository.UpdateEntity(stale, new AnonymousUserContextReader());
        await work.SaveChangesAsync();

        var user = User(h, first);
        Assert.That((user.Nickname, user.PushToken, user.Language), Is.EqualTo(("changed", Phone, Languages.ToSupported("sr"))));
    }

    [Test]
    public async Task SignUps_WithOneAddress_AtTheSameMoment_CreateOneAccount()
    {
        var h = NewHarness();
        await SeedRoleAsync(h);

        for (int i = 0; i < 10; i++)
        {
            string email = $"{Guid.NewGuid():N}@example.invalid";
            // Different case: it is still one address.
            string[] typed = [email, email.ToUpperInvariant()];
            var attempts = UsesPostgres
                ? await Task.WhenAll(typed.Select(e => Task.Run(() => TryRegisterAsync(h, e))))
                : [await TryRegisterAsync(h, typed[0]), await TryRegisterAsync(h, typed[1])];

            Assert.That(attempts.Count(ok => ok), Is.EqualTo(1), "one succeeds, the other hears the address is taken");
            await using var context = h.ReadContext();
            Assert.That(await context.Set<UserEntity>().CountAsync(x => x.Email == email), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task AddressesWithSeveralRows_StillFindTheAccount()
    {
        var h = NewHarness();
        await SeedRoleAsync(h);
        string email = $"{Guid.NewGuid():N}@example.invalid";
        Guid deleted = Guid.NewGuid(), older = Guid.NewGuid(), newer = Guid.NewGuid();
        await using var context = h.ReadContext();
        foreach (var (id, active, age) in new[] { (newer, true, 1), (deleted, false, 3), (older, true, 2) })
        {
            context.Add(new UserEntity
            {
                Id = id, Username = "u", Email = email, IsActive = active, UserRoleId = BasicRole, CreatedOn = DateTime.UtcNow.AddDays(-age),
            });
            await context.SaveChangesAsync();
        }

        await context.Set<UserEntity>().Where(x => x.Id == newer).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatedOn, DateTime.UtcNow.AddDays(-1)));
        await context.Set<UserEntity>().Where(x => x.Id == deleted).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatedOn, DateTime.UtcNow.AddDays(-3)));
        await context.Set<UserEntity>().Where(x => x.Id == older).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatedOn, DateTime.UtcNow.AddDays(-2)));

        var users = new TestUnitOfWorkFactory(h.ReadContext(), new LocalizationServiceFactory().CreateService()).CreateAppUnitOfWork().UserRepository;
        Assert.That((await users.GetByEmail(email))!.Id, Is.EqualTo(older));
        Assert.That((await users.ShallowGetByEmail(email))!.Id, Is.EqualTo(older));
    }

    private static readonly Guid BasicRole = Guid.Parse("6AB87F80-2DE2-4F95-BCE5-7B86F38E426F");

    private static async Task SeedRoleAsync(BracketTestHarness h)
    {
        await using var context = h.ReadContext();
        if (await context.Set<UserRoleEntity>().AnyAsync(x => x.Id == BasicRole)) return;
        context.Add(new UserRoleEntity { Id = BasicRole, SystemName = "BasicUser", DisplayName = "User" });
        await context.SaveChangesAsync();
    }

    private static async Task<bool> TryRegisterAsync(BracketTestHarness h, string email)
    {
        try
        {
            await h.NewUserServiceAsUser(Guid.NewGuid()).RegisterUser(
                new RegisterUserPostDto { Email = email, Password = "test-only" });
            return true;
        }
        catch (UserAlreadyExistsException)
        {
            return false;
        }
    }
}
