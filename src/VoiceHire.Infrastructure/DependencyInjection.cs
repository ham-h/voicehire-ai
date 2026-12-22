using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using VoiceHire.Application.Abstractions;
using VoiceHire.Application.Assessments;
using VoiceHire.Application.QuestionBank;
using VoiceHire.Infrastructure.Documents;
using VoiceHire.Infrastructure.AI;
using VoiceHire.Infrastructure.AI.Gemini;
using VoiceHire.Infrastructure.Background;
using VoiceHire.Infrastructure.Email;
using VoiceHire.Infrastructure.Persistence;

namespace VoiceHire.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");

        services.AddDbContext<VoiceHireDbContext>(o => o.UseSqlServer(connectionString));
        services.AddScoped<IAppDbContext>(sp => sp.GetRequiredService<VoiceHireDbContext>());
        services.AddScoped<PilotEnrollment>();
        services.Configure<PilotOptions>(configuration.GetSection(PilotOptions.Section));

        services.Configure<OpenAiOptions>(configuration.GetSection(OpenAiOptions.Section));
        services.Configure<GeminiOptions>(configuration.GetSection(GeminiOptions.Section));
        services.Configure<AiOptions>(configuration.GetSection(AiOptions.Section));

        // Voice interviews always use the OpenAI Realtime API.
        services.AddHttpClient<IRealtimeInterviewProvider, OpenAiRealtimeProvider>((sp, c) =>
            OpenAiRealtimeProvider.Configure(c, sp.GetRequiredService<IOptions<OpenAiOptions>>().Value));

        // Text chat, scoring and question import use the provider chosen by AI:Provider.
        var provider = configuration.GetSection(AiOptions.Section).Get<AiOptions>()?.Provider ?? AiProvider.OpenAI;
        if (provider == AiProvider.Gemini)
        {
            services.AddHttpClient<IStructuredJsonClient, GeminiStructuredJsonClient>(ConfigureGemini);
            services.AddHttpClient<ITextInterviewModel, GeminiTextInterviewModel>(ConfigureGemini);
        }
        else
        {
            services.AddHttpClient<IStructuredJsonClient, OpenAiStructuredJsonClient>(ConfigureOpenAi);
            services.AddHttpClient<ITextInterviewModel, OpenAiTextInterviewModel>(ConfigureOpenAi);
        }
        services.AddScoped<IAnswerAssessmentService, AnswerAssessmentService>();
        services.AddScoped<IQuestionExtractor, QuestionExtractor>();
        services.AddSingleton<IDocumentTextExtractor, DocumentTextExtractor>();

        services.AddSingleton<RealtimeCallMonitor>();
        services.AddSingleton<IRealtimeCallMonitor>(sp => sp.GetRequiredService<RealtimeCallMonitor>());
        services.AddHostedService(sp => sp.GetRequiredService<RealtimeCallMonitor>());

        services.AddSingleton<IInterviewEvents, InterviewEvents>();
        services.AddSingleton<ReportQueue>();
        services.AddSingleton<IReportQueue>(sp => sp.GetRequiredService<ReportQueue>());
        services.AddHostedService<ReportWorker>();
        services.AddHostedService<StaleInterviewCloser>();

        services.Configure<EmailOptions>(configuration.GetSection(EmailOptions.Section));
        services.AddTransient<SmtpMailer>();

        return services;
    }

    private static void ConfigureOpenAi(IServiceProvider sp, HttpClient client)
    {
        OpenAiRealtimeProvider.Configure(client, sp.GetRequiredService<IOptions<OpenAiOptions>>().Value);
        client.Timeout = TimeSpan.FromMinutes(3);
    }

    private static void ConfigureGemini(IServiceProvider sp, HttpClient client)
    {
        GeminiApi.Configure(client, sp.GetRequiredService<IOptions<GeminiOptions>>().Value);
        // Each attempt has its own, shorter limit (GeminiOptions); this is only a backstop.
        client.Timeout = TimeSpan.FromMinutes(10);
    }
}
