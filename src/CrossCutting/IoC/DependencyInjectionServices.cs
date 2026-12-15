using Aplication.Interfaces;
using Aplication.Services;
using Microsoft.Extensions.DependencyInjection;

namespace CrossCutting.IoC;

public static class DependencyInjectionServices
{
    public static IServiceCollection AddServices(this IServiceCollection services)
    {
        services.AddScoped<IMediaAssetService, MediaAssetService>();
        services.AddScoped<IPlatformPresetService, PlatformPresetService>();
        services.AddScoped<IImageProcessingJobService, ImageProcessingJobService>();
        services.AddScoped<IProcessedImageService, ProcessedImageService>();

        return services;
    }
}
