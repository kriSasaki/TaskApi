using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TaskApi;
using Xunit;

namespace TaskApi.Tests;

public class FakeMessagePublisher : IMessagePublisher
{
    public List<TaskItem> PublishedTasks { get; } = new();

    public Task PublishTaskCompletedAsync(TaskItem task)
    {
        PublishedTasks.Add(task);
        return Task.CompletedTask;
    }
}

public class CompleteTaskIntegrationTest : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly FakeMessagePublisher _fakePublisher;

    public CompleteTaskIntegrationTest(WebApplicationFactory<Program> factory)
    {
        _fakePublisher = new FakeMessagePublisher();

        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("environment", "Testing");
            builder.ConfigureServices(services =>
            {
                var toRemove = services
                    .Where(d => d.ServiceType.FullName != null &&
                               (d.ServiceType.FullName.Contains("EntityFrameworkCore") ||
                                d.ServiceType == typeof(TaskDbContext)))
                    .ToList();
                foreach (var s in toRemove)
                    services.Remove(s);

                services.AddDbContext<TaskDbContext>(options =>
                    options.UseInMemoryDatabase("TestDb"));

                var rabbitDescriptor = services.SingleOrDefault(
                    d => d.ServiceType == typeof(IMessagePublisher));
                if (rabbitDescriptor != null)
                    services.Remove(rabbitDescriptor);

                services.AddSingleton<IMessagePublisher>(_fakePublisher);
            });
        });
    }

    [Fact]
    public async Task CreateAndComplete_TaskItem_SendsMessageToRabbitMQ()
    {
        var client = _factory.CreateClient();

        var createResponse = await client.PostAsJsonAsync("/tasks", new
        {
            title = "Buy milk",
            priority = "High"
        });

        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var created = await createResponse.Content.ReadFromJsonAsync<TaskItem>();
        Assert.NotNull(created);
        Assert.Equal("Buy milk", created.Title);
        Assert.False(created.IsCompleted);
        Assert.Null(created.CompletedAt);

        var completeResponse = await client.PutAsJsonAsync($"/tasks/{created.Id}/complete", new { });

        Assert.Equal(HttpStatusCode.OK, completeResponse.StatusCode);

        var completed = await completeResponse.Content.ReadFromJsonAsync<TaskItem>();
        Assert.NotNull(completed);
        Assert.True(completed.IsCompleted);
        Assert.NotNull(completed.CompletedAt);

        await Task.Delay(100);

        Assert.Single(_fakePublisher.PublishedTasks);
        var published = _fakePublisher.PublishedTasks[0];
        Assert.Equal(created.Id, published.Id);
        Assert.Equal("Buy milk", published.Title);
        Assert.Equal(Priority.High, published.Priority);
    }

    [Fact]
    public async Task Complete_AlreadyCompletedTask_Returns409()
    {
        var client = _factory.CreateClient();

        var createResponse = await client.PostAsJsonAsync("/tasks", new { title = "Test task" });
        var created = await createResponse.Content.ReadFromJsonAsync<TaskItem>();

        await client.PutAsJsonAsync($"/tasks/{created!.Id}/complete", new { });

        var secondComplete = await client.PutAsJsonAsync($"/tasks/{created.Id}/complete", new { });
        Assert.Equal(HttpStatusCode.Conflict, secondComplete.StatusCode);
    }

    [Fact]
    public async Task Create_WithEmptyTitle_Returns400()
    {
        var client = _factory.CreateClient();

        var response = await client.PostAsJsonAsync("/tasks", new { title = "" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}