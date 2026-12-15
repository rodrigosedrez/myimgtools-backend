using System.Security.Claims;
using Aplication.DTOs.Common;
using Aplication.DTOs.ImageProcessingJobs;
using Aplication.DTOs.MediaAssets;
using Aplication.DTOs.PlatformPresets;
using Aplication.DTOs.ProcessedImages;
using Aplication.Interfaces;
using Domain.Enums;
using MainApi.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace MyImgTools.UnitTests.MainApi;

public class ControllersTests
{
    private static void SetAuthenticatedUser(ControllerBase controller, Guid ownerId, string claimType = ClaimTypes.NameIdentifier)
    {
        var claims = new[] { new Claim(claimType, ownerId.ToString()) };
        var identity = new ClaimsIdentity(claims, "JwtBearer");
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(identity)
            }
        };
    }

    private static void SetAnonymousUser(ControllerBase controller)
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity())
            }
        };
    }

    [Fact]
    public async Task MediaAssetsController_WithoutJwtOwnerClaim_ShouldReturnUnauthorized()
    {
        var service = new Mock<IMediaAssetService>();
        var controller = new MediaAssetsController(service.Object);
        SetAnonymousUser(controller);

        var result = await controller.GetAll(CancellationToken.None);

        Assert.IsType<UnauthorizedObjectResult>(result.Result);
    }

    [Fact]
    public async Task MediaAssetsController_CreateAndGetById_ShouldReturnExpectedResults()
    {
        var ownerId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var response = new MediaAssetResponse(
            assetId, ownerId, "foto.jpg", "k/foto.jpg", "image/jpeg",
            MediaType.Image, 12345, new DimensionsDto(1000, 1000, 1), null,
            DateTime.UtcNow, null, []);

        var service = new Mock<IMediaAssetService>();
        service.Setup(s => s.CreateAsync(ownerId, It.IsAny<CreateMediaAssetRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);
        service.Setup(s => s.GetByIdAsync(assetId, ownerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);
        service.Setup(s => s.DeleteAsync(assetId, ownerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var controller = new MediaAssetsController(service.Object);
        SetAuthenticatedUser(controller, ownerId, claimType: "sub");

        var createResult = await controller.Create(
            new CreateMediaAssetRequest("foto.jpg", "k/foto.jpg", "image/jpeg", MediaType.Image, 12345),
            CancellationToken.None);

        var createdAt = Assert.IsType<CreatedAtActionResult>(createResult.Result);
        Assert.Equal(response, createdAt.Value);

        var getResult = await controller.GetById(assetId, CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(getResult.Result);
        Assert.Equal(response, ok.Value);

        var deleteResult = await controller.Delete(assetId, CancellationToken.None);
        Assert.IsType<NoContentResult>(deleteResult);
    }

    [Fact]
    public async Task PlatformPresetsController_GetByIdNotFound_And_Create_ShouldWork()
    {
        var ownerId = Guid.NewGuid();
        var presetId = Guid.NewGuid();
        var response = new PlatformPresetResponse(
            presetId, "ML 1200", EcommercePlatform.MercadoLivre, "Mercado Livre", null, PresetImageType.ProductMain, new DimensionsDto(1200, 1200, 1),
            ImageFormat.WebP, 85, null, "#FFFFFF", "Foto principal 1:1", null, "Foto principal 1:1 (1200x1200 px · WebP · Qualidade 85% · Fundo #FFFFFF)", false, ownerId, DateTime.UtcNow, null);

        var service = new Mock<IPlatformPresetService>();
        service.Setup(s => s.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PlatformPresetResponse?)null);
        service.Setup(s => s.CreateAsync(ownerId, It.IsAny<CreatePlatformPresetRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        var controller = new PlatformPresetsController(service.Object);
        SetAuthenticatedUser(controller, ownerId);

        var notFound = await controller.GetById(Guid.NewGuid(), CancellationToken.None);
        Assert.IsType<NotFoundResult>(notFound.Result);

        var created = await controller.Create(
            new CreatePlatformPresetRequest("ML 1200", EcommercePlatform.MercadoLivre, new DimensionsDto(1200, 1200)),
            CancellationToken.None);
        var createdAt = Assert.IsType<CreatedAtActionResult>(created.Result);
        Assert.Equal(response, createdAt.Value);
    }

    [Fact]
    public async Task ImageProcessingJobsController_CreateAndLifecycleEndpoints_ShouldWork()
    {
        var ownerId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var pending = new ImageProcessingJobResponse(
            jobId, ownerId, assetId, EcommercePlatform.MercadoLivre, "Mercado Livre", [], [], ProcessingStatus.Pending, CropMode.Smart,
            null, null, null, DateTime.UtcNow, null, null, []);
        var running = pending with { Status = ProcessingStatus.Processing };

        var service = new Mock<IImageProcessingJobService>();
        service.Setup(s => s.CreateAsync(ownerId, It.IsAny<CreateImageProcessingJobRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(pending);
        service.Setup(s => s.StartProcessingAsync(jobId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(running);

        var controller = new ImageProcessingJobsController(service.Object);
        SetAuthenticatedUser(controller, ownerId);

        var created = await controller.Create(new CreateImageProcessingJobRequest(assetId), CancellationToken.None);
        Assert.IsType<CreatedAtActionResult>(created.Result);

        var started = await controller.Start(jobId, CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(started.Result);
        Assert.Equal(running, ok.Value);
    }

    [Fact]
    public async Task ProcessedImagesController_CreateAndDelete_ShouldWork()
    {
        var imageId = Guid.NewGuid();
        var response = new ProcessedImageResponse(
            imageId, Guid.NewGuid(), Guid.NewGuid(), null, EcommercePlatform.Amazon,
            "amz.jpg", "out/amz.jpg", ImageFormat.Jpeg, new DimensionsDto(2000, 2000, 1),
            80000, false, DateTime.UtcNow, null);

        var service = new Mock<IProcessedImageService>();
        service.Setup(s => s.CreateAsync(It.IsAny<CreateProcessedImageRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);
        service.Setup(s => s.DeleteAsync(imageId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var controller = new ProcessedImagesController(service.Object);
        SetAuthenticatedUser(controller, Guid.NewGuid());

        var created = await controller.Create(
            new CreateProcessedImageRequest(
                response.MediaAssetId,
                response.ProcessingJobId,
                EcommercePlatform.Amazon,
                "amz.jpg",
                "out/amz.jpg",
                ImageFormat.Jpeg,
                new DimensionsDto(2000, 2000),
                80000),
            CancellationToken.None);

        Assert.IsType<CreatedAtActionResult>(created.Result);

        var deleteMissing = await controller.Delete(imageId, CancellationToken.None);
        Assert.IsType<NotFoundResult>(deleteMissing);
    }
}
