using System.IdentityModel.Tokens.Jwt;
using System.Text;
using System.Threading.RateLimiting;
using ImperadorBarberShop.Api.Middleware;
using ImperadorBarberShop.Application;
using ImperadorBarberShop.Infrastructure;
using ImperadorBarberShop.Infrastructure.Persistence;
using ImperadorBarberShop.Domain.Interfaces;
using ImperadorBarberShop.Infrastructure.Services;
using ImperadorBarberShop.Infrastructure.Settings;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;

// Keep JWT claim names as-is (no mapping to CLR claim types)
JwtSecurityTokenHandler.DefaultInboundClaimTypeMap.Clear();

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);

builder.Services.AddControllers()
    .AddJsonOptions(opts =>
        opts.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Barbearia Phelipe do Corte API",
        Version = "v1",
        Description = "API para agendamento de serviços na Barbearia Phelipe do Corte."
    });
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "JWT Authorization header. Exemplo: Bearer {token}",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT"
    });
    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
            },
            Array.Empty<string>()
        }
    });
});

// JWT Authentication
var jwtSettings = builder.Configuration.GetSection(JwtSettings.SectionName).Get<JwtSettings>()
    ?? throw new InvalidOperationException("JWT settings are not configured.");

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSettings.Secret)),
            ValidateIssuer = true,
            ValidIssuer = jwtSettings.Issuer,
            ValidateAudience = true,
            ValidAudience = jwtSettings.Audience,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero
        };
    });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("RequireBarberRole", policy => policy.RequireClaim("role", "Barber"));
    options.AddPolicy("RequireAdminRole", policy => policy.RequireClaim("role", "Admin"));
});

// CORS — allow only the configured frontend origins. Accepts a comma-separated
// list so apex and www can coexist in production, and so a dev machine can serve
// both http://localhost:3000 and its LAN address when testing on a real phone.
var frontendOrigins = (builder.Configuration["FrontendUrl"] ?? "http://localhost:3000")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .Select(origin => origin.TrimEnd('/'))
    .ToArray();
builder.Services.AddCors(options =>
{
    options.AddPolicy("FrontendPolicy", policy =>
        policy.WithOrigins(frontendOrigins)
              .AllowAnyHeader()
              .AllowAnyMethod());
});

// Anti-spam: cap public appointment creation per client IP. A second,
// phone-number-based check lives in CreateAppointmentCommandHandler since the
// rate limiter's partition key cannot see the deserialized request body.
builder.Services.AddRateLimiter(options =>
{
    // Default RejectionStatusCode for AddFixedWindowLimiter is 503 — override to the
    // semantically correct 429 so clients (and tests) can distinguish "rate limited"
    // from "server unavailable".
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.AddPolicy("appointment-creation", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                Window = TimeSpan.FromHours(1),
                PermitLimit = 5,
                QueueLimit = 0
            }));
});

var app = builder.Build();

// Auto-migrate and seed on startup (all environments)
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await db.Database.MigrateAsync();
    // Enable WAL mode for SQLite: allows concurrent reads during writes
    await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
    var seeder = scope.ServiceProvider.GetRequiredService<AdminSeedService>();
    await seeder.SeedAsync();
}

// Bootstrap AppSettings defaults and Evolution API config from env vars on first run
using (var settingsScope = app.Services.CreateScope())
{
    var settingsRepo = settingsScope.ServiceProvider.GetRequiredService<IAppSettingsRepository>();
    var existing = await settingsRepo.GetAllAsync();

    var defaults = new Dictionary<string, string>
    {
        ["notifications:channels"] = "email",
        ["notifications:reminderMinutesBefore"] = "60",
    };
    foreach (var (key, val) in defaults)
        if (!existing.ContainsKey(key))
            await settingsRepo.SetAsync(key, val);

    // Config de infraestrutura: a variável de ambiente manda em todo boot. Não é
    // editável pelo painel admin, então trocar a URL/chave da Evolution no host
    // precisa valer sem mexer no banco.
    var infraFromEnv = new Dictionary<string, string>
    {
        ["whatsapp:evolutionApiUrl"] = "WHATSAPP__EVOLUTIONAPIURL",
        ["whatsapp:evolutionApiKey"] = "WHATSAPP__EVOLUTIONAPIKEY",
        ["whatsapp:instanceName"]    = "WHATSAPP__INSTANCENAME",
    };
    foreach (var (key, envVar) in infraFromEnv)
    {
        var envVal = Environment.GetEnvironmentVariable(envVar);
        if (string.IsNullOrEmpty(envVal)) continue;
        if (existing.TryGetValue(key, out var current) && current == envVal) continue;
        await settingsRepo.SetAsync(key, envVal);
    }

    // Preferências editáveis no painel admin: a env var só semeia o primeiro
    // valor, senão cada restart desfaria o que o admin escolheu na tela.
    var seedFromEnv = new Dictionary<string, string>
    {
        ["notifications:channels"] = "NOTIFICATIONS__CHANNELS",
    };
    foreach (var (key, envVar) in seedFromEnv)
    {
        var envVal = Environment.GetEnvironmentVariable(envVar);
        if (!string.IsNullOrEmpty(envVal) && !existing.ContainsKey(key))
            await settingsRepo.SetAsync(key, envVal);
    }
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(c => c.SwaggerEndpoint("/swagger/v1/swagger.json", "Phelipe do Corte API v1"));
}

app.UseMiddleware<ExceptionHandlingMiddleware>();
app.UseHttpsRedirection();
app.UseCors("FrontendPolicy");
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapControllers();

app.Run();

// Needed for WebApplicationFactory in integration tests
public partial class Program { }
