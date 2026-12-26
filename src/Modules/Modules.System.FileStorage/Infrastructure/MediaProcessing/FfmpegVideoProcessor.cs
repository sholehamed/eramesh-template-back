using FFMpegCore;
using FFMpegCore.Enums;
using Microsoft.Extensions.Configuration;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Application.Models;
using System.Diagnostics;
using System.Drawing;

namespace Modules.System.FileStorage.Infrastructure.MediaProcessing
{
    public class FfmpegVideoProcessor : IVideoProcessor
    {
        private readonly string _outputFormat;

        public FfmpegVideoProcessor(IConfiguration configuration)
        {
            _outputFormat = configuration["videoOutput"]?
                .Trim()
                .ToLowerInvariant() ?? "mp4";
        }

        public async Task<VideoProcessResult> ProcessAsync(
            string inputFilePath,
            string workingDirectory,
            CancellationToken cancellationToken = default)
        {
            Directory.CreateDirectory(workingDirectory);

            var thumbnailPath = Path.Combine(
                workingDirectory,
                "thumb.jpg");

            var optimizedPath = Path.Combine(
                workingDirectory,
                $"optimized.{_outputFormat}");

            var analysis = await FFProbe.AnalyseAsync(
                inputFilePath,
                cancellationToken: cancellationToken);

            var videoStream = analysis.VideoStreams.FirstOrDefault();
            var duration = analysis.Duration;

            switch (_outputFormat)
            {
                case "mp4":
                    await ProcessMp4(
                        inputFilePath,
                        optimizedPath,
                        duration,
                        cancellationToken);
                    break;

                case "webm":
                    await ProcessWebm(
                        inputFilePath,
                        optimizedPath,
                        duration,
                        cancellationToken);
                    break;

                default:
                    throw new NotSupportedException(
                        $"Video format '{_outputFormat}' is not supported.");
            }

            cancellationToken.ThrowIfCancellationRequested();

            var snapshotTime = duration > TimeSpan.FromSeconds(1)
                ? TimeSpan.FromSeconds(1)
                : TimeSpan.Zero;

            FFMpeg.Snapshot(
                inputFilePath,
                thumbnailPath,
                new Size(320, 180),
                snapshotTime);

            var optimizedBytes = await File.ReadAllBytesAsync(
                optimizedPath,
                cancellationToken);

            var thumbBytes = await File.ReadAllBytesAsync(
                thumbnailPath,
                cancellationToken);

            return new VideoProcessResult
            {
                OptimizedContentType = $"video/{_outputFormat}",
                OptimizedExtension = $".{_outputFormat}",
                OptimizedFileName = $"optimized.{_outputFormat}",
                OptimizedBytes = optimizedBytes,
                ThumbnailBytes = thumbBytes,
                Width = videoStream?.Width,
                Height = videoStream?.Height,
                DurationSeconds = duration.TotalSeconds
            };
        }

        private static async Task ProcessMp4(
            string inputFilePath,
            string optimizedPath,
            TimeSpan duration,
            CancellationToken cancellationToken)
        {
            var stopwatch = Stopwatch.StartNew();

            await FFMpegArguments
                .FromFileInput(inputFilePath)
                .OutputToFile(optimizedPath, true, options => options
                    .WithVideoCodec(VideoCodec.LibX264)
                    .WithAudioCodec(AudioCodec.Aac)
                    .WithConstantRateFactor(28)
                    .WithFastStart())
                .NotifyOnProgress(
    processed => ReportProgress(processed, duration, stopwatch))
                .CancellableThrough(cancellationToken)
                .ProcessAsynchronously();
        }

        private static async Task ProcessWebm(
            string inputFilePath,
            string optimizedPath,
            TimeSpan duration,
            CancellationToken cancellationToken)
        {
            var stopwatch = Stopwatch.StartNew();

            await FFMpegArguments
                .FromFileInput(inputFilePath)
                .OutputToFile(optimizedPath, true, options => options
                    .WithCustomArgument("-c:v libvpx-vp9")
                    .WithCustomArgument("-crf 32")
                    .WithCustomArgument("-b:v 0")
                    .WithCustomArgument("-c:a libopus"))
                .NotifyOnProgress(
    processed => ReportProgress(processed, duration, stopwatch))
                .CancellableThrough(cancellationToken)
                .ProcessAsynchronously();
        }

        private static void ReportProgress(
    TimeSpan processed,
    TimeSpan duration,
    Stopwatch stopwatch)
        {
            var percent = duration.TotalSeconds > 0
                ? Math.Clamp(
                    processed.TotalSeconds / duration.TotalSeconds * 100.0,
                    0.0,
                    100.0)
                : 0.0;

            var elapsed = stopwatch.Elapsed;

            TimeSpan? remaining = null;

            if (percent > 0)
            {
                var totalEstimatedSeconds =
                    elapsed.TotalSeconds / (percent / 100.0);

                var remainingSeconds =
                    totalEstimatedSeconds - elapsed.TotalSeconds;

                remaining = TimeSpan.FromSeconds(
                    Math.Max(0, remainingSeconds));
            }

            Console.WriteLine(
                $"Progress: {percent:0.00}% | " +
                $"Elapsed: {elapsed:hh\\:mm\\:ss} | " +
                $"Remaining: " +
                $"{remaining?.ToString(@"hh\:mm\:ss") ?? "calculating..."}");
        }
    }
}