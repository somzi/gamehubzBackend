using System;
using System.Net;
using System.Threading.Tasks;

using GameHubz.Logic.Services;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using StackExchange.Redis;

namespace GameHubz.Logic.Test.Services;

[TestFixture]
internal sealed class RedisCacheStampTests
{
    [Test]
    public async Task RemovingAPattern_ChangesItsStamp_AndNoOther()
    {
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(x => x.GetEndPoints(It.IsAny<bool>())).Returns(Array.Empty<EndPoint>());
        var cache = new RedisCacheService(
            new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())), redis.Object);

        Assert.That(await cache.GetRemovalStampAsync("bracket:1:*"), Is.Null);

        await cache.RemoveByPatternAsync("bracket:1:*");
        var first = await cache.GetRemovalStampAsync("bracket:1:*");
        await cache.RemoveByPatternAsync("bracket:1:*");
        var second = await cache.GetRemovalStampAsync("bracket:1:*");

        Assert.That(first, Is.Not.Null);
        Assert.That(second, Is.Not.Null.And.Not.EqualTo(first));
        Assert.That(await cache.GetRemovalStampAsync("bracket:2:*"), Is.Null);
    }
}
