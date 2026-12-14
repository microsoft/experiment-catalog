using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Newtonsoft.Json;

namespace Catalog;

internal static class ExperimentJsonlParser
{
    public static Experiment ParseHeaderOnly(ReadOnlySpan<byte> bytes)
    {
        var line = ReadFirstLine(bytes);
        if (line.IsEmpty)
        {
            throw new Exception("no experiment info was found in the file.");
        }

        var headerText = Encoding.UTF8.GetString(StripBom(line));
        return JsonConvert.DeserializeObject<Experiment>(headerText)
            ?? throw new Exception("the experiment info was corrupt.");
    }

    public static Experiment ParseFull(ReadOnlySpan<byte> bytes)
    {
        var offset = 0;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            offset = 3;
        }

        if (!TryReadNextLine(bytes, ref offset, out var headerLine))
        {
            throw new Exception("no experiment info was found in the file.");
        }

        var experiment = JsonConvert.DeserializeObject<Experiment>(Encoding.UTF8.GetString(headerLine))
            ?? throw new Exception("the experiment info was corrupt.");
        experiment.Results = new List<Result>();
        experiment.Statistics = new List<Statistics>();

        while (TryReadNextLine(bytes, ref offset, out var line))
        {
            var trimmed = TrimAsciiWhitespace(line);
            if (trimmed.IsEmpty) continue;

            if (!TryApplyResultLineFast(experiment, trimmed))
            {
                experiment.ApplyStorageRecord(Encoding.UTF8.GetString(trimmed));
            }
        }

        return experiment;
    }

    public static byte[] ReadAllBytes(Stream stream)
    {
        if (stream is MemoryStream memoryStream && memoryStream.TryGetBuffer(out var segment) && segment.Offset == 0 && segment.Count == segment.Array!.Length)
        {
            return segment.Array;
        }

        if (stream is MemoryStream ms)
        {
            return ms.ToArray();
        }

        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static ReadOnlySpan<byte> ReadFirstLine(ReadOnlySpan<byte> bytes)
    {
        var idx = bytes.IndexOf((byte)'\n');
        var line = idx >= 0 ? bytes[..idx] : bytes;
        if (!line.IsEmpty && line[^1] == (byte)'\r')
        {
            line = line[..^1];
        }
        return line;
    }

    private static ReadOnlySpan<byte> StripBom(ReadOnlySpan<byte> line)
    {
        if (line.Length >= 3 && line[0] == 0xEF && line[1] == 0xBB && line[2] == 0xBF)
        {
            return line[3..];
        }
        return line;
    }

    private static bool TryReadNextLine(ReadOnlySpan<byte> bytes, ref int offset, out ReadOnlySpan<byte> line)
    {
        if (offset >= bytes.Length)
        {
            line = default;
            return false;
        }

        var remaining = bytes[offset..];
        var newlineIdx = remaining.IndexOf((byte)'\n');
        if (newlineIdx >= 0)
        {
            line = remaining[..newlineIdx];
            offset += newlineIdx + 1;
        }
        else
        {
            line = remaining;
            offset = bytes.Length;
        }

        if (!line.IsEmpty && line[^1] == (byte)'\r')
        {
            line = line[..^1];
        }

        return true;
    }

    private static ReadOnlySpan<byte> TrimAsciiWhitespace(ReadOnlySpan<byte> span)
    {
        int start = 0;
        int end = span.Length - 1;
        while (start <= end && span[start] <= (byte)' ') start++;
        while (end >= start && span[end] <= (byte)' ') end--;
        return start <= end ? span[start..(end + 1)] : default;
    }

    private static bool TryApplyResultLineFast(Experiment experiment, ReadOnlySpan<byte> utf8Line)
    {
        try
        {
            var reader = new Utf8JsonReader(utf8Line);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            string? recordType = null;
            string? refName = null;
            string? setName = null;
            string? groundTruthUri = null;
            string? inferenceUri = null;
            string? evaluationUri = null;
            Dictionary<string, Metric>? metrics = null;
            List<Annotation>? annotations = null;
            Dictionary<string, PolicyResult>? policyResults = null;
            DateTime created = default;
            bool hasCreated = false;
            int? runtime = null;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    return false;
                }

                if (reader.ValueTextEquals("x"u8))
                {
                    if (!reader.Read()) return false;
                    recordType = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
                    if (recordType is "P" or "X")
                    {
                        // Let ApplyStorageRecord handle statistics and hidden-set markers with full fidelity.
                        return false;
                    }
                }
                else if (reader.ValueTextEquals("ref"u8))
                {
                    if (!reader.Read()) return false;
                    refName = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
                }
                else if (reader.ValueTextEquals("set"u8))
                {
                    if (!reader.Read()) return false;
                    setName = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
                }
                else if (reader.ValueTextEquals("ground_truth_uri"u8))
                {
                    if (!reader.Read()) return false;
                    groundTruthUri = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
                }
                else if (reader.ValueTextEquals("inference_uri"u8))
                {
                    if (!reader.Read()) return false;
                    inferenceUri = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
                }
                else if (reader.ValueTextEquals("evaluation_uri"u8))
                {
                    if (!reader.Read()) return false;
                    evaluationUri = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
                }
                else if (reader.ValueTextEquals("created"u8))
                {
                    if (!reader.Read()) return false;
                    if (reader.TokenType == JsonTokenType.String && reader.TryGetDateTime(out var dt))
                    {
                        created = dt;
                        hasCreated = true;
                    }
                    else if (reader.TokenType != JsonTokenType.Null)
                    {
                        return false;
                    }
                }
                else if (reader.ValueTextEquals("runtime"u8))
                {
                    if (!reader.Read()) return false;
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var rt))
                    {
                        runtime = rt;
                    }
                    else if (reader.TokenType != JsonTokenType.Null)
                    {
                        return false;
                    }
                }
                else if (reader.ValueTextEquals("metrics"u8))
                {
                    if (!reader.Read()) return false;
                    if (reader.TokenType == JsonTokenType.Null)
                    {
                        metrics = null;
                    }
                    else if (!TryReadMetrics(ref reader, out metrics))
                    {
                        return false;
                    }
                }
                else if (reader.ValueTextEquals("annotations"u8))
                {
                    if (!reader.Read()) return false;
                    if (reader.TokenType == JsonTokenType.Null)
                    {
                        annotations = null;
                    }
                    else if (!TryReadAnnotations(ref reader, out annotations))
                    {
                        return false;
                    }
                }
                else if (reader.ValueTextEquals("policy_results"u8))
                {
                    if (!reader.Read()) return false;
                    if (reader.TokenType == JsonTokenType.Null)
                    {
                        policyResults = null;
                    }
                    else
                    {
                        // Uncommon field — fall back to Newtonsoft for exact casing/schema handling.
                        return false;
                    }
                }
                else
                {
                    if (!reader.Read()) return false;
                    reader.Skip();
                }
            }

            var result = new Result
            {
                X = recordType,
                Ref = refName,
                Set = setName,
                GroundTruthUri = groundTruthUri,
                InferenceUri = inferenceUri,
                EvaluationUri = evaluationUri,
                Metrics = metrics,
                Annotations = annotations,
                PolicyResults = policyResults,
                Runtime = runtime,
            };
            if (hasCreated)
            {
                result.Created = created;
            }

            experiment.Results!.Add(result);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryReadMetrics(ref Utf8JsonReader reader, out Dictionary<string, Metric>? metrics)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            metrics = null;
            return false;
        }

        metrics = new Dictionary<string, Metric>(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return true;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                return false;
            }

            var key = reader.GetString()!;
            if (!reader.Read()) return false;
            if (reader.TokenType == JsonTokenType.Null)
            {
                continue;
            }

            if (!TryReadMetric(ref reader, out var metric))
            {
                return false;
            }

            metrics[key] = metric;
        }

        return false;
    }

    private static bool TryReadMetric(ref Utf8JsonReader reader, out Metric metric)
    {
        metric = new Metric();
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            return false;
        }

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return true;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                return false;
            }

            if (reader.ValueTextEquals("value"u8))
            {
                if (!reader.Read()) return false;
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetDecimal(out var d))
                {
                    metric.Value = d;
                }
                else if (reader.TokenType != JsonTokenType.Null)
                {
                    return false;
                }
            }
            else if (reader.ValueTextEquals("classification"u8))
            {
                if (!reader.Read()) return false;
                metric.Classification = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
            }
            else if (reader.ValueTextEquals("retrieval"u8))
            {
                if (!reader.Read()) return false;
                if (reader.TokenType == JsonTokenType.Null)
                {
                    metric.Retrieval = null;
                }
                else if (!TryReadRetrieval(ref reader, out var retrieval))
                {
                    return false;
                }
                else
                {
                    metric.Retrieval = retrieval;
                }
            }
            else if (reader.ValueTextEquals("count"u8))
            {
                if (!reader.Read()) return false;
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var c)) metric.Count = c;
                else if (reader.TokenType != JsonTokenType.Null) return false;
            }
            else if (reader.ValueTextEquals("unique_refs"u8))
            {
                if (!reader.Read()) return false;
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var ur)) metric.UniqueRefs = ur;
                else if (reader.TokenType != JsonTokenType.Null) return false;
            }
            else if (reader.ValueTextEquals("normalized"u8))
            {
                if (!reader.Read()) return false;
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetDecimal(out var n)) metric.Normalized = n;
                else if (reader.TokenType != JsonTokenType.Null) return false;
            }
            else if (reader.ValueTextEquals("std_dev"u8))
            {
                if (!reader.Read()) return false;
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetDecimal(out var sd)) metric.StdDev = sd;
                else if (reader.TokenType != JsonTokenType.Null) return false;
            }
            else if (reader.ValueTextEquals("coefficient_of_variation"u8))
            {
                if (!reader.Read()) return false;
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetDecimal(out var cv)) metric.CoefficientOfVariation = cv;
                else if (reader.TokenType != JsonTokenType.Null) return false;
            }
            else if (reader.ValueTextEquals("range"u8))
            {
                if (!reader.Read()) return false;
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetDecimal(out var r)) metric.Range = r;
                else if (reader.TokenType != JsonTokenType.Null) return false;
            }
            else if (reader.ValueTextEquals("range_min"u8))
            {
                if (!reader.Read()) return false;
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetDecimal(out var rmin)) metric.RangeMin = rmin;
                else if (reader.TokenType != JsonTokenType.Null) return false;
            }
            else if (reader.ValueTextEquals("range_max"u8))
            {
                if (!reader.Read()) return false;
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetDecimal(out var rmax)) metric.RangeMax = rmax;
                else if (reader.TokenType != JsonTokenType.Null) return false;
            }
            else if (reader.ValueTextEquals("p_value"u8))
            {
                if (!reader.Read()) return false;
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetDecimal(out var pv)) metric.PValue = pv;
                else if (reader.TokenType != JsonTokenType.Null) return false;
            }
            else if (reader.ValueTextEquals("ci_lower"u8))
            {
                if (!reader.Read()) return false;
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetDecimal(out var cil)) metric.CILower = cil;
                else if (reader.TokenType != JsonTokenType.Null) return false;
            }
            else if (reader.ValueTextEquals("ci_upper"u8))
            {
                if (!reader.Read()) return false;
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetDecimal(out var ciu)) metric.CIUpper = ciu;
                else if (reader.TokenType != JsonTokenType.Null) return false;
            }
            else if (reader.ValueTextEquals("wins"u8))
            {
                if (!reader.Read()) return false;
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var w)) metric.Wins = w;
                else if (reader.TokenType != JsonTokenType.Null) return false;
            }
            else if (reader.ValueTextEquals("ties"u8))
            {
                if (!reader.Read()) return false;
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var t)) metric.Ties = t;
                else if (reader.TokenType != JsonTokenType.Null) return false;
            }
            else if (reader.ValueTextEquals("aggregate_function"u8))
            {
                if (!reader.Read()) return false;
                if (reader.TokenType == JsonTokenType.String && Enum.TryParse<AggregateFunctions>(reader.GetString(), true, out var af))
                {
                    metric.AggregateFunction = af;
                }
                else if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var afInt))
                {
                    metric.AggregateFunction = (AggregateFunctions)afInt;
                }
                else if (reader.TokenType != JsonTokenType.Null)
                {
                    return false;
                }
            }
            else
            {
                if (!reader.Read()) return false;
                reader.Skip();
            }
        }

        return false;
    }

    private static bool TryReadRetrieval(ref Utf8JsonReader reader, out RetrievalValue? retrieval)
    {
        retrieval = null;
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            return false;
        }

        List<string>? found = null;
        List<string>? expected = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                if (found is null || expected is null) return false;
                retrieval = new RetrievalValue { Found = found, Expected = expected };
                return true;
            }

            if (reader.TokenType != JsonTokenType.PropertyName) return false;

            if (reader.ValueTextEquals("found"u8))
            {
                if (!reader.Read() || !TryReadStringList(ref reader, out found)) return false;
            }
            else if (reader.ValueTextEquals("expected"u8))
            {
                if (!reader.Read() || !TryReadStringList(ref reader, out expected)) return false;
            }
            else
            {
                if (!reader.Read()) return false;
                reader.Skip();
            }
        }

        return false;
    }

    private static bool TryReadStringList(ref Utf8JsonReader reader, out List<string>? list)
    {
        list = null;
        if (reader.TokenType != JsonTokenType.StartArray) return false;
        list = new List<string>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray) return true;
            if (reader.TokenType != JsonTokenType.String) return false;
            list.Add(reader.GetString()!);
        }
        return false;
    }

    private static bool TryReadAnnotations(ref Utf8JsonReader reader, out List<Annotation>? annotations)
    {
        annotations = null;
        if (reader.TokenType != JsonTokenType.StartArray) return false;
        annotations = new List<Annotation>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray) return true;
            if (reader.TokenType != JsonTokenType.StartObject) return false;

            string? text = null;
            string? uri = null;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) break;
                if (reader.TokenType != JsonTokenType.PropertyName) return false;
                if (reader.ValueTextEquals("text"u8))
                {
                    if (!reader.Read()) return false;
                    text = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
                }
                else if (reader.ValueTextEquals("uri"u8))
                {
                    if (!reader.Read()) return false;
                    uri = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
                }
                else
                {
                    if (!reader.Read()) return false;
                    reader.Skip();
                }
            }

            if (text is null) return false;
            annotations.Add(new Annotation { Text = text, Uri = uri });
        }
        return false;
    }
}
