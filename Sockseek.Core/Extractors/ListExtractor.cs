using Sockseek.Api;
using System.Text;

using Sockseek.Core.Models;
using Sockseek.Core.Jobs;
using Sockseek.Core.Settings;

namespace Sockseek.Core.Extractors;
    public class ListExtractor : IExtractor, IInputMatcher
    {
        public JobSourceInfo? DescribeSource(ExtractJob source, Job item)
        {
            if (ReferenceEquals(source, item)) return new(Detail: "List import", PreviewDetail: "List import");
            if (item is not JobList list) return null;
            string detail = $"{list.Count} source {(list.Count == 1 ? "item" : "items")}";
            return new(Detail: detail, PreviewDetail: detail);
        }

        string? listFilePath = null;
        private readonly PathVariableContext pathVariables;

        public ListExtractor()
            : this(PathVariableContext.Empty)
        {
        }

        public ListExtractor(PathVariableContext pathVariables)
        {
            this.pathVariables = pathVariables;
        }

        public static bool InputMatches(string input)
        {
            return !input.IsInternetUrl();
        }

        public async Task<Job> ExtractAsync(string input, ExtractionSettings extraction, ExtractorContext? context = null)
        {
            var maxTracks = extraction.MaxTracks;
            var offset    = extraction.Offset;
            var reverse   = extraction.Reverse;

            listFilePath = Utils.ExpandVariables(input, pathVariables);

            if (!File.Exists(listFilePath))
                throw new FileNotFoundException($"List file '{listFilePath}' not found");

            var lines = await File.ReadAllLinesAsync(listFilePath);

            var result = new JobList
            {
                ItemName = Path.GetFileNameWithoutExtension(listFilePath).Trim(), EnablesIndexByDefault = true,
                SourceCollectionInputType = InputType.List,
            };

            int step  = reverse ? -1 : 1;
            int start = reverse ? lines.Length - 1 : 0;
            int count = 0;
            int added = 0;

            for (int i = start; i < lines.Length && i >= 0; i += step)
            {
                var line = lines[i].Trim();

                if (line.Length == 0 || line.StartsWith('#')) continue;
                if (count++ < offset) continue;
                if (added >= maxTracks) break;

                ExtractionMode? requestedModeOverride;
                List<string> fields;
                FileConditionPatch?      extractorCond           = null;
                FileConditionPatch?      extractorPrefCond       = null;
                FolderConditionPatch?    extractorFolderCond     = null;
                FolderConditionPatch?    extractorPrefFolderCond = null;

                try
                {
                    (requestedModeOverride, fields) = ParseLine(line);

                    if (fields.Count >= 2)
                    {
                        extractorFolderCond = new FolderConditionPatch();
                        extractorCond = Services.ConditionParser.ParseFileConditions(fields[1], extractorFolderCond);
                    }
                    if (fields.Count >= 3)
                    {
                        extractorPrefFolderCond = new FolderConditionPatch();
                        extractorPrefCond = Services.ConditionParser.ParseFileConditions(fields[2], extractorPrefFolderCond);
                    }
                }
                catch (Exception e)
                {
                    throw new InvalidDataException($"Error parsing list file '{listFilePath}' at line {i + 1}: {e.Message}");
                }

                var ej = new ExtractJob(fields[0])
                {
                    RequestedModeOverride = requestedModeOverride,
                    ExtractorCond           = extractorCond,
                    ExtractorPrefCond       = extractorPrefCond,
                    ExtractorFolderCond     = extractorFolderCond,
                    ExtractorPrefFolderCond = extractorPrefFolderCond,
                    EnablesIndexByDefault   = true,
                    LineNumber              = i + 1,
                    ItemNumber              = offset + added + 1,
                    SourceMutation          = SourceMutation.ClearTextLine(listFilePath!, i + 1, lines[i], offset + added + 1),
                };

                result.Add(ej);
                added++;
            }

            return result;
        }

        /// <summary>What each line of a list asks for, without its conditions.</summary>
        internal static IEnumerable<string> InputsOf(string text)
        {
            // Split as a file is, which also loses its byte order mark.
            using var reader = new StringReader(text.TrimStart('\uFEFF'));
            while (reader.ReadLine()?.Trim() is { } line)
            {
                if (line.Length == 0 || line.StartsWith('#')) continue;
                List<string> fields;
                try { (_, fields) = ParseLine(line); }
                catch (FormatException) { continue; } // The list itself is refused for it.
                yield return fields[0];
            }
        }

        static (ExtractionMode? Mode, List<string> Fields) ParseLine(string input)
        {
            ExtractionMode? mode = input.StartsWith("a:") ? ExtractionMode.Album : input.StartsWith("s:") ? ExtractionMode.Song : null;
            if (mode is not null) input = input[2..].TrimStart();

            var fields = new List<string>();
            bool inQuotes    = false;
            var currentField = new StringBuilder();

            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];

                if (c == '"')
                {
                    inQuotes = !inQuotes;
                }
                else if (!inQuotes && c is ' ' or '\t')
                {
                    int whitespaceStart = i;
                    while (i + 1 < input.Length && input[i + 1] is ' ' or '\t')
                        i++;

                    if (c == ' ' && i == whitespaceStart)
                    {
                        currentField.Append(c);
                    }
                    else
                    {
                        fields.Add(currentField.ToString());
                        currentField.Clear();
                    }
                }
                else
                {
                    currentField.Append(c);
                }
            }

            if (inQuotes)
                throw new FormatException("Unclosed double quote.");

            fields.Add(currentField.ToString());
            if (fields.Count > 3)
                throw new FormatException($"Expected at most 3 fields, found {fields.Count}.");
            if (string.IsNullOrWhiteSpace(fields[0]))
                throw new FormatException("Missing input field.");

            return (mode, fields);
        }

    }
