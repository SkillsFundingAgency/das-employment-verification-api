using System.Net.Http.Json;
using NUnit.Framework;
using WireMock.Server;

namespace SFA.DAS.EmploymentVerificationService.Specs.StepDefinitions;

[Category("SpecsInfrastructure")]
public sealed class RegistrationStubTests
{
    [Test]
    public async Task RecordsSuccessiveRegistrationResponsesAndRequestCorrelations()
    {
        using var api = WireMockServer.Start();
        using var http = new HttpClient();
        TestSession.SetRegistrationResponses(api, 200, 503, 400);
        var url = api.Urls[0].TrimEnd('/') + "/api/EmploymentCheck/RegisterCheck";
        var correlations = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var expectedStatuses = new[] { 200, 503, 400 };
        for (var index = 0; index < correlations.Length; index++)
        {
            using var response = await http.PostAsJsonAsync(url, new { correlationId = correlations[index], uln = 1234567890 });
            Assert.That((int)response.StatusCode, Is.EqualTo(expectedStatuses[index]));
        }

        var posts = TestSession.RegistrationPosts(api);
        Assert.That(posts.Select(post => post.CheckCorrelationId), Is.EqualTo(correlations));
        Assert.That(posts.Select(post => post.StatusCode), Is.EqualTo(expectedStatuses));
        Assert.That(posts.Select(post => post.Body.GetProperty("uln").GetInt64()), Is.All.EqualTo(1234567890));
    }
}
