using Microsoft.Extensions.Logging;
using UmbraSync.Interop.Ipc;
using UmbraSync.Services.CharaData.Models;

namespace UmbraSync.Services.CharaData;

public sealed record UfcTextureResult(byte[] Content, bool Complete);

public sealed class UfcTextureOptimizer(ILogger<UfcTextureOptimizer> logger, IpcManager ipcManager)
{
    public async Task<UfcTextureResult> OptimizeAsync(byte[] tex, IReadOnlyCollection<string> gamePaths, UfcQuality quality, string workDir, CancellationToken token)
    {
        if (!UfcTexture.IsPlain2D(tex) || UfcTexture.IsIndexMap(gamePaths)) return new UfcTextureResult(tex, Complete: true);

        var result = tex;
        if (quality == UfcQuality.Light && UfcTexture.ExceedsLightSize(result))
        {
            result = UfcTexture.DropTopMip(result) ?? result;
        }

        if (UfcTexture.IsNormalMap(gamePaths) || !UfcTexture.CanConvertToBc7(result)) return new UfcTextureResult(result, Complete: true);
        if (!ipcManager.Penumbra.APIAvailable) return new UfcTextureResult(result, Complete: false);

        var id = Guid.NewGuid().ToString("N");
        var inputPath = Path.Combine(workDir, id + ".in.tex");
        var outputPath = Path.Combine(workDir, id + ".out.tex");
        try
        {
            await File.WriteAllBytesAsync(inputPath, result, token).ConfigureAwait(false);
            if (!await ipcManager.Penumbra.ConvertTextureToBc7Async(logger, inputPath, outputPath).ConfigureAwait(false))
                return new UfcTextureResult(result, Complete: false);

            var converted = await File.ReadAllBytesAsync(outputPath, token).ConfigureAwait(false);
            bool valid = UfcTexture.IsBc7(converted);
            return new UfcTextureResult(valid && converted.Length < result.Length ? converted : result, valid);
        }
        finally
        {
            TryDeleteFile(inputPath);
            TryDeleteFile(outputPath);
        }
    }

    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not delete {path}", path);
        }
    }
}
