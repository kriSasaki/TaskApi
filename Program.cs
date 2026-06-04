using Microsoft.EntityFrameworkCore;
using TaskApi;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
});

#region Services

builder.Services.AddDbContext<TaskDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Postgres")));

builder.Services.AddSingleton<IMessagePublisher, RabbitMqPublisher>();

builder.Services.AddHostedService<DatabaseInitializer>();

#endregion

var app = builder.Build();

#region Migrations
// Migrations are applied by DatabaseInitializer hosted service
#endregion

#region Endpoints

app.MapPost("/tasks", async (CreateTaskRequest req, TaskDbContext db) =>
{
    if (string.IsNullOrWhiteSpace(req.Title))
        return Results.BadRequest(new { error = "Title is required" });

    if (req.Title.Length > 200)
        return Results.BadRequest(new { error = "Title must be 200 characters or less" });

    var task = new TaskItem
    {
        Id = Guid.NewGuid(),
        Title = req.Title.Trim(),
        IsCompleted = false,
        CreatedAt = DateTimeOffset.UtcNow,
        CompletedAt = null,
        Priority = req.Priority ?? Priority.Medium
    };

    db.Tasks.Add(task);
    await db.SaveChangesAsync();

    return Results.Created($"/tasks/{task.Id}", task);
});

app.MapGet("/tasks", async (TaskDbContext db) =>
{
    var tasks = await db.Tasks
        .OrderByDescending(t => t.CreatedAt)
        .ToListAsync();

    return Results.Ok(tasks);
});

app.MapPut("/tasks/{id:guid}/complete", async (
    Guid id,
    TaskDbContext db,
    IMessagePublisher publisher,
    ILogger<Program> logger) =>
{
    var task = await db.Tasks.FindAsync(id);

    if (task is null)
        return Results.NotFound(new { error = "Task not found" });

    if (task.IsCompleted)
        return Results.Conflict(new { error = "Task is already completed" });

    task.IsCompleted = true;
    task.CompletedAt = DateTimeOffset.UtcNow;

    try
    {
        await db.SaveChangesAsync();
    }
    catch (DbUpdateConcurrencyException)
    {
        return Results.Conflict(new { error = "Conflict: task was completed by a concurrent request" });
    }

    _ = publisher.PublishTaskCompletedAsync(task);

    return Results.Ok(task);
});

app.MapDelete("/tasks/{id:guid}", async (Guid id, TaskDbContext db) =>
{
    var task = await db.Tasks.FindAsync(id);

    if (task is null)
        return Results.NotFound(new { error = "Task not found" });

    db.Tasks.Remove(task);
    await db.SaveChangesAsync();

    return Results.NoContent();
});

#endregion

app.Lifetime.ApplicationStopping.Register(() =>
{
    var publisher = app.Services.GetRequiredService<IMessagePublisher>();
    if (publisher is RabbitMqPublisher rmq)
    {
        Task.Delay(TimeSpan.FromSeconds(5)).Wait();
        rmq.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
    }
});

app.Run();

public partial class Program { }

public class DatabaseInitializer : IHostedService
{
    private readonly IServiceProvider _services;
    private readonly IHostEnvironment _env;

    public DatabaseInitializer(IServiceProvider services, IHostEnvironment env)
    {
        _services = services;
        _env = env;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_env.IsEnvironment("Testing")) return;

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaskDbContext>();
        await db.Database.MigrateAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

#region Request DTOs

public record CreateTaskRequest(string Title, Priority? Priority);

#endregion
