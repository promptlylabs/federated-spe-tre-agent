using Submission.Api.Repositories.DbContexts;
using Submission.Api.Services.Contract;
using Submission.Api.Services;
using Submission.Api.Services.TaskSigning;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Serilog;
using System.Net;

using Newtonsoft.Json;
using EasyNetQ;
using FiveSafesTes.Core.Models;
using FiveSafesTes.Core.Models.Settings;
using FiveSafesTes.Core.Models.ViewModels;
using FiveSafesTes.Core.Rabbit;
using FiveSafesTes.Core.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using NETCore.MailKit.Extensions;
using NETCore.MailKit.Infrastructure.Internal;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.FeatureManagement;
using Serilog.Events;
using Submission.Api.Constants;
using Submission.Api.Models;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHealthChecks();

ConfigurationManager configuration = builder.Configuration;
IWebHostEnvironment environment = builder.Environment;

Log.Logger = CreateSerilogLogger(configuration, environment);
Log.Information("API logging LastStatusUpdate.");

// Add services to the container.
builder.Services.AddControllersWithViews().AddNewtonsoftJson(options =>
    {
        options.SerializerSettings.ReferenceLoopHandling = ReferenceLoopHandling.Ignore;
        options.SerializerSettings.PreserveReferencesHandling = PreserveReferencesHandling.Objects;
    }
);
builder.Services.AddDbContextPool<ApplicationDbContext>(options => options
    .UseLazyLoadingProxies()
    .UseNpgsql(
    builder.Configuration.GetConnectionString("DefaultConnection")
));
if (configuration["SuppressAntiforgery"] != null && configuration["SuppressAntiforgery"].ToLower() == "true")
{
    Log.Warning("{Function} Disabling Anti Forgery token. Only do if testing", "Main");
    builder.Services.AddAntiforgery(options => options.SuppressXFrameOptionsHeader = true);
    builder.Services.AddDataProtection()
        .PersistKeysToFileSystem(new DirectoryInfo("/root/.aspnet/DataProtection-Keys"))
        .DisableAutomaticKeyGeneration();
}
//Add Services
AddServices(builder);

//Add Dependancies
AddDependencies(builder, configuration);
AddVaultServices(builder, configuration);
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders =
        ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;

    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});


builder.Services.AddFeatureManagement(
  builder.Configuration.GetSection("Features"));
builder.Services.Configure<RabbitMQSetting>(configuration.GetSection("RabbitMQ"));
builder.Services.AddTransient(cfg => cfg.GetService<IOptions<RabbitMQSetting>>().Value);
var bus =
builder.Services.AddSingleton(RabbitHutch.CreateBus($"host={configuration["RabbitMQ:HostAddress"]}:{int.Parse(configuration["RabbitMQ:PortNumber"])};virtualHost={configuration["RabbitMQ:VirtualHost"]};username={configuration["RabbitMQ:Username"]};password={configuration["RabbitMQ:Password"]}"));
await SetUpRabbitMQ.DoItSubmissionAsync(configuration["RabbitMQ:HostAddress"], configuration["RabbitMQ:PortNumber"], configuration["RabbitMQ:VirtualHost"], configuration["RabbitMQ:Username"], configuration["RabbitMQ:Password"]);

var submissionKeyCloakSettings = new SubmissionKeyCloakSettings();
configuration.Bind(nameof(submissionKeyCloakSettings), submissionKeyCloakSettings);
var keycloakDemomode = configuration["KeycloakDemoMode"].ToLower() == "true";

submissionKeyCloakSettings.KeycloakDemoMode = keycloakDemomode;
builder.Services.AddSingleton(submissionKeyCloakSettings);

builder.Services.Configure<KestrelServerOptions>(options =>
{
    options.Limits.MaxRequestBodySize = int.MaxValue; // Adjust this as needed
});

var minioSettings = new MinioSettings();
configuration.Bind(nameof(MinioSettings), minioSettings);
builder.Services.AddSingleton(minioSettings);

var federatedResultsStorageSettings = FederatedResultsStorageSettings.FromConfiguration(configuration);
// A missing setting is a deployment error: without it every federated result is refused with 503 and every TRE
// re-uploads on every poll. Unreachable storage, in contrast, never blocks startup (see EnsureReadyAsync below).
var missingFederatedSettings = federatedResultsStorageSettings.MissingSettings();
if (missingFederatedSettings.Count > 0 && !Microsoft.EntityFrameworkCore.EF.IsDesignTime)
{
    throw new InvalidOperationException(
        "Federated results storage is not configured. Set: " + string.Join(", ", missingFederatedSettings));
}
builder.Services.AddSingleton(federatedResultsStorageSettings);
var federatedTaskSettings = FederatedTaskSettings.FromConfiguration(configuration);
var federatedTaskSettingsProblems = federatedTaskSettings.Problems();
if (federatedTaskSettingsProblems.Count > 0 && !Microsoft.EntityFrameworkCore.EF.IsDesignTime)
{
    throw new InvalidOperationException("Federated task settings are wrong: " + string.Join("; ", federatedTaskSettingsProblems));
}
builder.Services.AddSingleton(federatedTaskSettings);
if (federatedTaskSettings.DevRunnerImageProblem(environment.IsDevelopment()) is { } devRunnerImageProblem
    && !Microsoft.EntityFrameworkCore.EF.IsDesignTime)
{
    Log.Warning("{Problem}", devRunnerImageProblem);
}
if (federatedTaskSettings.SmallNumberMinimum < 1 && !Microsoft.EntityFrameworkCore.EF.IsDesignTime)
{
    Log.Warning("FederatedTaskSettings:SmallNumberMinimum is {Value}; 1 is used. Keep it equal to the aggregator's and SPMS's ACRO minimum",
        federatedTaskSettings.SmallNumberMinimum);
}
builder.Services.AddSingleton<IFederatedResultStore>(_ => new RustFsFederatedResultStore(federatedResultsStorageSettings));
builder.Services.AddSingleton<IFederatedTaskDispatch, AgentPollDispatch>();
// Intake checks each study's data permit with DAAMS. Without an address every study is refused with permit_unavailable,
// so a missing setting is logged here; startup goes on, as the rest of Submission doesn't need DAAMS.
var daamsSettings = configuration.GetSection(DaamsSettings.SectionName).Get<DaamsSettings>() ?? new DaamsSettings();
if (string.IsNullOrWhiteSpace(daamsSettings.BaseUrl) && !Microsoft.EntityFrameworkCore.EF.IsDesignTime)
{
    Log.Error("DaamsSettings:BaseUrl is not set: every federated study is refused with permit_unavailable");
}
builder.Services.AddSingleton(daamsSettings);
// Looks up Europe/Lisbon once at startup; PermitEnd logs an error if the server has no data for it.
_ = PermitEnd.LisbonKnown;
// Redirects are not followed: the handler would send X-API-Key to wherever DAAMS (or a proxy) points, and a 3xx answer is
// read as DAAMS being unavailable.
builder.Services.AddHttpClient<IDaamsPermits, DaamsPermitsClient>(client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
// Intake signs each hospital's task with Vault Transit; without an address every study is refused with signing_unavailable.
var taskSigningSettings = configuration.GetSection(TaskSigningSettings.SectionName).Get<TaskSigningSettings>() ?? new TaskSigningSettings();
if (string.IsNullOrWhiteSpace(taskSigningSettings.VaultAddress) && !Microsoft.EntityFrameworkCore.EF.IsDesignTime)
{
    Log.Error("TaskSigning:VaultAddress is not set: every federated study is refused with signing_unavailable");
}
builder.Services.AddSingleton(taskSigningSettings);
builder.Services.AddHttpClient(nameof(VaultTransitSigner));
// One signer for the process, so the Vault token is reused across requests.
builder.Services.AddSingleton<ITaskSigner>(sp => new VaultTransitSigner(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(VaultTransitSigner)), taskSigningSettings));


var emailSettings = new EmailSettings();
configuration.Bind(nameof(emailSettings), emailSettings);
builder.Services.AddSingleton(emailSettings);


builder.Services.AddHostedService<ConsumeInternalMessageService>();
builder.Services.AddHostedService<FederatedStudySweep>();
var TVP = new TokenValidationParameters
{
    ValidateAudience = true,
    ValidAudiences = submissionKeyCloakSettings.ValidAudiences.Trim().Split(',').ToList(),
    ValidIssuer = submissionKeyCloakSettings.Authority,
    ValidateIssuerSigningKey = true,
    ValidateIssuer = false,
    ValidateLifetime = true
};
Log.Information($"Check TokenValidationParams for Issuer {submissionKeyCloakSettings.Authority}");

builder.Services.AddTransient<IClaimsTransformation, ClaimsTransformerBL>();


builder.Services.AddMailKit(optionBuilder =>
{
    optionBuilder.UseMailKit(new MailKitOptions
    {
        Server = emailSettings.Host,
        Port = emailSettings.Port,
        SenderName = emailSettings.FromDisplayName,
        SenderEmail = emailSettings.FromAddress,

        // can be optional with no authentication 
        //Account = Configuration["Account"],
        //Password = Configuration["Password"],
        // enable ssl or tls
        Security = emailSettings.EnableSSL
    });
});

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
    .AddJwtBearer(options =>
    {
        if (submissionKeyCloakSettings.Proxy)
        {
            options.BackchannelHttpHandler = new HttpClientHandler
            {
                UseProxy = true,
                UseDefaultCredentials = true,
                Proxy = new WebProxy()
                {
                    Address = new Uri(submissionKeyCloakSettings.ProxyAddresURL),
                    BypassList = new[] { submissionKeyCloakSettings.BypassProxy }
                }
            };
        }
        
        options.Authority = submissionKeyCloakSettings.Authority;
        options.Audience = submissionKeyCloakSettings.ClientId;          
        options.MetadataAddress = submissionKeyCloakSettings.MetadataAddress;

        options.RequireHttpsMetadata = submissionKeyCloakSettings.RequireHttpsMetadata;
        options.IncludeErrorDetails = true;

        options.TokenValidationParameters = TVP;
        options.Events = new JwtBearerEvents
        {
            OnForbidden = context =>
            {
                return context.Response.CompleteAsync();
            },
            OnTokenValidated = context =>
            {
                return Task.CompletedTask;
            },
            OnAuthenticationFailed = context =>
            {
                context.Response.StatusCode = 401;
                return context.Response.CompleteAsync();
            },
            OnMessageReceived = context =>
            {
                string accessToken = context.Request.Query["access_token"];
                PathString path = context.HttpContext.Request.Path;

                return Task.CompletedTask;
            },
            OnChallenge = context =>
            {
                return Task.CompletedTask;
            }
        };
    });



// - authorize here
builder.Services.AddAuthorization();

var app = builder.Build();

var serviceScopeFactory = app.Services.GetRequiredService<IServiceScopeFactory>();
app.MapHealthChecks("/health");

app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedProto
});
// --- Session Token


// Swagger
app.UseSwagger();
app.UseSwaggerUI(c =>
{
    c.EnableValidator(null);
    c.SwaggerEndpoint("/swagger/ga4gh-tes/swagger.json", $"GA4GH TES API");
    c.SwaggerEndpoint("/swagger/v1/swagger.json", $"{environment.ApplicationName} v1");
    c.OAuthClientId(submissionKeyCloakSettings.ClientId);
    c.OAuthAppName(submissionKeyCloakSettings.ClientId);
});


// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    //app.UseDeveloperExceptionPage();
}

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}




using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    var keytoken = scope.ServiceProvider.GetRequiredService<IKeycloakTokenApiHelper>();
    var miniosettings = scope.ServiceProvider.GetRequiredService<MinioSettings>();
    var miniohelper = scope.ServiceProvider.GetRequiredService<IMinioHelper>();
    var userService = scope.ServiceProvider.GetRequiredService<IKeycloakMinioUserService>();
    IFeatureManager featureManager = app.Services.GetRequiredService<IFeatureManager>();

    
    db.Database.Migrate();

    // Runs in the background so an unreachable RustFS cannot delay startup. EnsureReadyAsync catches and logs every
    // failure, and the first write creates a missing bucket anyway.
    var federatedResultStore = app.Services.GetRequiredService<IFederatedResultStore>();
    _ = Task.Run(federatedResultStore.EnsureReadyAsync);
    var keycloakAdminService = scope.ServiceProvider.GetRequiredService<IKeycloakAdminService>();
    var vaultCredentialsService = scope.ServiceProvider.GetRequiredService<IVaultCredentialsService>();
    var initialiser = new DataInitialiser(miniosettings, db, keytoken, userService, miniohelper,
        keycloakAdminService, vaultCredentialsService);
    if (await featureManager.IsEnabledAsync(FeatureFlags.SeedDemoData))
    {
        await initialiser.SeedDemoDataAsync();
    }
}



//app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    db.Database.Migrate();
}
Serilog.ILogger CreateSerilogLogger(ConfigurationManager configuration, IWebHostEnvironment environment)
{
    var seqServerUrl = configuration["Serilog:SeqServerUrl"];
    var seqApiKey = configuration["Serilog:SeqApiKey"];
    var logLevelValue = configuration["Serilog:MinimumLevel:Default"];
    var logLevel = Enum.TryParse<LogEventLevel>(logLevelValue, true, out var parsedLevel)
        ? parsedLevel
        : LogEventLevel.Information;



    return new LoggerConfiguration()
    .MinimumLevel.Is(logLevel)
    .Enrich.WithProperty("ApplicationContext", environment.ApplicationName)
    .Enrich.FromLogContext()
    .WriteTo.Console(restrictedToMinimumLevel: logLevel)
    .WriteTo.Seq(seqServerUrl, apiKey: seqApiKey)
    .ReadFrom.Configuration(configuration)
    .CreateLogger();
}

void AddDependencies(WebApplicationBuilder builder, ConfigurationManager configuration)
{

    builder.Services.AddHttpContextAccessor();


    
    builder.Services.AddScoped<IMinioHelper, MinioHelper>();
    builder.Services.AddScoped<IKeycloakMinioUserService, KeycloakMinioUserService>();
    builder.Services.AddScoped<IProjectS3AccessKeyService, ProjectS3AccessKeyService>();
    builder.Services.AddScoped<IKeycloakTokenApiHelper, KeycloakTokenApiHelper>();
    builder.Services.AddScoped<IKeyCloakService, KeyCloakService>();
    builder.Services.AddScoped<IKeycloakAdminService, KeycloakAdminService>();
    builder.Services.AddScoped<IDareEmailService, DareEmailService>();
    


}

void AddVaultServices(WebApplicationBuilder builder, ConfigurationManager configuration)
{
  //Configure Vault settings
  builder.Services.Configure<VaultSettings>(
        configuration.GetSection("VaultSettings"));

  // Register HttpClient for Vault service
  builder.Services.AddHttpClient<IVaultCredentialsService, VaultCredentialsService>((sp, client) =>
  {
        var options = sp.GetRequiredService<IOptions<VaultSettings>>().Value;

        client.BaseAddress = new Uri(options.BaseUrl);
        client.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
        client.DefaultRequestHeaders.Add("X-Vault-Token", options.Token);
        client.DefaultRequestHeaders.Accept.Add(
            new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
  });
}

void AddServices(WebApplicationBuilder builder)
{
    builder.Services.AddHttpClient();
    // Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
    builder.Services.AddEndpointsApiExplorer();
    //TODO
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen(c =>
      {
        c.EnableAnnotations();
        c.UseOneOfForPolymorphism();
        // GA4GH TES API Docs definition
        c.SwaggerDoc("ga4gh-tes", new()
          {
            Title = "GA4GH TES API",
            Version = "v1.1.0",
            Description = "A GA4GH TES API implementation"
          }
        );
        c.SwaggerDoc("v1", new OpenApiInfo { Title = environment.ApplicationName, Version = "v1" });

        var securityScheme = new OpenApiSecurityScheme
        {
          Name = "JWT Authentication",
          Description = "Enter JWT token.",
          In = ParameterLocation.Header,
          Type = SecuritySchemeType.Http,
          Scheme = "bearer",
          BearerFormat = "JWT",
          Reference = new OpenApiReference
          {
            Id = JwtBearerDefaults.AuthenticationScheme,
            Type = ReferenceType.SecurityScheme
          }
        };

        c.AddSecurityDefinition(securityScheme.Reference.Id, securityScheme);
        c.AddSecurityRequirement(new OpenApiSecurityRequirement
        {
          { securityScheme, new string[] { } }
        });
      }
    );

}

app.Run();

