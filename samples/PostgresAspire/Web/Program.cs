using Microsoft.EntityFrameworkCore;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
string connectionString = builder.Configuration.GetConnectionString("postgres")
    ?? throw new InvalidOperationException("Aspire must supply ConnectionStrings__postgres.");
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddDbContext<NotesDb>((services, options) => options.UseNpgsql(services.GetRequiredService<NpgsqlDataSource>()));
var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<NotesDb>();
    await db.Database.MigrateAsync();
}

app.MapGet("/health", async (NotesDb db, CancellationToken token) =>
    await db.Database.CanConnectAsync(token) ? Results.Ok() : Results.StatusCode(503));
app.MapPost("/notes", async (NoteInput input, NotesDb db, CancellationToken token) =>
{
    if (!IsValid(input)) return Results.BadRequest("Use between 1 and 160 characters.");
    var note = new Note { Id = Guid.NewGuid(), Text = input.Text! };
    db.Notes.Add(note);
    await db.SaveChangesAsync(token);
    return Results.Created($"/notes/{note.Id}", note);
});
app.MapGet("/notes/{id:guid}", async (Guid id, NotesDb db, CancellationToken token) =>
    await db.Notes.FindAsync([id], token) is Note note ? Results.Ok(note) : Results.NotFound());
app.MapPut("/notes/{id:guid}", async (Guid id, NoteInput input, NotesDb db, CancellationToken token) =>
{
    if (!IsValid(input)) return Results.BadRequest("Use between 1 and 160 characters.");
    if (await db.Notes.FindAsync([id], token) is not Note note) return Results.NotFound();
    note.Text = input.Text!;
    await db.SaveChangesAsync(token);
    return Results.Ok(note);
});
app.MapDelete("/notes/{id:guid}", async (Guid id, NotesDb db, CancellationToken token) =>
{
    if (await db.Notes.FindAsync([id], token) is not Note note) return Results.NotFound();
    db.Notes.Remove(note);
    await db.SaveChangesAsync(token);
    return Results.NoContent();
});
app.MapGet("/postgres", Compatibility.ReadServerAsync);
app.MapPost("/compatibility", Compatibility.RunAsync);
app.Run();

static bool IsValid(NoteInput input) => input.Text is { Length: >= 1 and <= 160 } && !string.IsNullOrWhiteSpace(input.Text);

internal sealed record NoteInput(string? Text);

internal sealed class Note
{
    public Guid Id { get; init; }
    public string Text { get; set; } = "";
}

internal sealed class NotesDb(DbContextOptions<NotesDb> options) : DbContext(options)
{
    public DbSet<Note> Notes => Set<Note>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Note>(entity =>
        {
            entity.ToTable("notes");
            entity.HasKey(note => note.Id);
            entity.Property(note => note.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(note => note.Text).HasColumnName("body").HasMaxLength(160).IsRequired();
        });
    }
}
