// Copyright (c) aicd0. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using ComicReaderUWP.SDK.Models;
using ComicReaderUWP.SDK.Plugins;
using ComicReaderUWP.SDK.Plugins.Comic;
using ComicReaderUWP.SDK.Plugins.Common;
using ComicReaderUWP.SDK.Plugins.UI;
using ComicReaderUWP.SDK.Plugins.UI.Menu;

using DuplicationDetection.Utils;

using Microsoft.UI.Xaml.Controls;

namespace DuplicationDetection;

public class DuplicationDetectionPlugin : IPlugin
{
    private const string TAG = nameof(DuplicationDetectionPlugin);
    private const int MAX_RESULT_COUNT = 100;

    string IPlugin.Name => "DuplicationDetection";

    string IPlugin.Publisher => "aicd0";

    string IPlugin.Description => "";

    IconSource? IPlugin.Icon => null;

    string IPlugin.Version => "1.2.2";

    void IPlugin.Initialize(IPluginContext context)
    {
        PluginService.Initialize(context);
        context.ComicMenuItemCreator = new MainPageMoreMenuItemCreator(this);
    }

    private async Task DetectDuplication(IReadOnlyList<IComicModel> comics)
    {
        DetectionResult result = await Task.Run(() => DetectDuplicationAsync(comics));

        StringBuilder resultBuilder = new();
        if (result.FailedComics.Count > 0)
        {
            resultBuilder.AppendLine("Failed comics:");
            foreach (string name in result.FailedComics)
            {
                resultBuilder.AppendLine(name);
            }
        }

        if (result.ErrorImages.Count > 0)
        {
            resultBuilder.AppendLine("Error images:");
            foreach (string name in result.ErrorImages)
            {
                resultBuilder.AppendLine(name);
            }
        }

        resultBuilder.AppendLine("Most similar images:");
        foreach ((Tuple<ImageModel, ImageModel> element, double priority) in result.SimilarImages)
        {
            resultBuilder.AppendLine($"{element.Item1.Name}, {element.Item2.Name} ({priority})");
        }

        string content = resultBuilder.ToString();
        DialogOptions options = new DialogOptions.Builder()
            .SetTitle("Detection result")
            .SetContent(content)
            .SetPrimaryButtonText("OK")
            .Build();
        await PluginService.PluginContext.EnqueueDialog(options);
    }

    private static async Task<DetectionResult> DetectDuplicationAsync(IReadOnlyList<IComicModel> comics)
    {
        DetectionResult result = new();
        ImageInfoDatabase database = new(PluginService.PluginContext.RegistryDatabase);
        CoenM.ImageHash.HashAlgorithms.PerceptualHash algorithm = new();
        List<ImageModel> detectingImages = [];
        bool showComicName = comics.Count > 1;

        foreach (IComicModel comic in comics)
        {
            string comicName = GetComicName(comic);
            try
            {
                await CollectComicImages(comic, comicName, showComicName, database, algorithm, detectingImages, result);
            }
            catch (Exception ex)
            {
                PluginService.PluginContext.Logger.E(TAG, $"Failed to process comic '{comicName}'.", ex);
                result.FailedComics.Add(comicName);
            }
        }

        PriorityQueue<Tuple<ImageModel, ImageModel>, double> similarities = new();
        for (int i = 0; i < detectingImages.Count; i++)
        {
            for (int j = i + 1; j < detectingImages.Count; j++)
            {
                ImageModel image1 = detectingImages[i];
                ImageModel image2 = detectingImages[j];
                double similarity = CalculateSimilarity(image1, image2);

                if (similarities.Count < MAX_RESULT_COUNT)
                {
                    similarities.Enqueue(new(image1, image2), similarity);
                    continue;
                }

                if (similarities.TryPeek(out _, out double minSimilarity) && similarity < minSimilarity)
                {
                    continue;
                }

                similarities.EnqueueDequeue(new(image1, image2), similarity);
            }
        }

        result.SimilarImages.AddRange(similarities.UnorderedItems.OrderByDescending(x => x.Priority));
        return result;
    }

    private static async Task CollectComicImages(
        IComicModel comic,
        string comicName,
        bool showComicName,
        ImageInfoDatabase database,
        CoenM.ImageHash.HashAlgorithms.PerceptualHash algorithm,
        List<ImageModel> detectingImages,
        DetectionResult result)
    {
        using IComicConnection? connection = await comic.Open();
        if (connection is null)
        {
            result.FailedComics.Add(comicName);
            return;
        }

        List<ImageModel> comicImages = [];
        int imageCount = connection.ImageCount;
        for (int i = 0; i < imageCount; i++)
        {
            string imageName = connection.GetImageName(i);
            if (string.IsNullOrEmpty(imageName))
            {
                imageName = $"Page {i + 1}";
            }

            string displayName = showComicName ? $"{comicName} / {imageName}" : imageName;
            ImageModel imageModel = new() { Name = displayName };

            IImageSource? imageSource = connection.GetImage(i);
            using IImageConnection? imageConnection = imageSource is null ? null : await imageSource.Open();
            if (imageConnection is null)
            {
                result.ErrorImages.Add(displayName);
                continue;
            }

            string imageKey = $"{comic.Id}#{i}";
            string? signature = imageConnection.Fingerprint;

            if (comic.Id >= 0 &&
                signature is not null &&
                database.TryGetImageInfo(imageKey, out ImageInfoDatabase.ImageInfo? info) &&
                info.Signature == signature &&
                ulong.TryParse(info.PHash, System.Globalization.NumberStyles.HexNumber, null, out ulong pHash))
            {
                imageModel.PHash = pHash;
                comicImages.Add(imageModel);
                continue;
            }

            using Stream? imageStream = await imageConnection.OpenImageStream();
            if (imageStream is null)
            {
                result.ErrorImages.Add(displayName);
                continue;
            }

            try
            {
                using var image = SixLabors.ImageSharp.Image.Load<SixLabors.ImageSharp.PixelFormats.Rgba32>(imageStream);
                pHash = algorithm.Hash(image);
            }
            catch (Exception)
            {
                result.ErrorImages.Add(displayName);
                continue;
            }

            imageModel.PHash = pHash;
            comicImages.Add(imageModel);

            if (comic.Id >= 0 && signature is not null)
            {
                info = new()
                {
                    Signature = signature,
                    PHash = pHash.ToString("X")
                };
                database.SetImageInfo(imageKey, info);
            }
        }

        detectingImages.AddRange(comicImages);
    }

    private static string GetComicName(IComicModel comic)
    {
        if (!string.IsNullOrEmpty(comic.Title1))
        {
            return comic.Title1;
        }

        if (!string.IsNullOrEmpty(comic.Title2))
        {
            return comic.Title2;
        }

        return comic.Location;
    }

    private static double CalculateSimilarity(ImageModel info1, ImageModel info2)
    {
        return CoenM.ImageHash.CompareHash.Similarity(info1.PHash, info2.PHash);
    }

    private class DetectionResult
    {
        public List<string> FailedComics { get; } = [];
        public List<string> ErrorImages { get; } = [];
        public List<(Tuple<ImageModel, ImageModel> Element, double Priority)> SimilarImages { get; } = [];
    }

    private class ImageModel
    {
        public required string Name { get; set; }
        public ulong PHash { get; set; }
    }

    private class MainPageMoreMenuItemCreator(DuplicationDetectionPlugin plugin) : IComicMenuItemCreator
    {
        public IEnumerable<IMenuItem> CreateMenuItems(IWindowContext windowContext, IComicModel primary, IEnumerable<IComicModel> selection)
        {
            List<IComicModel> comics = [.. selection];
            if (comics.Count == 0)
            {
                comics.Add(primary);
            }

            return (IMenuItem[])[
                new SimpleMenuItem()
                {
                    Text = "Detect duplication",
                    Click = () => CoroutineUtils.Run(() => PluginService.PluginContext.WithBusyState(() => plugin.DetectDuplication(comics))),
                }
            ];
        }
    }
}
