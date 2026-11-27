namespace UnityMicroFund.API.Areas.OCR.Services;

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using UnityMicroFund.API.Areas.OCR.DTOs;

public class OcrService : IOcrService
{
    private readonly IWebHostEnvironment _environment;
    private readonly ILogger<OcrService> _logger;

    public OcrService(IWebHostEnvironment environment, ILogger<OcrService> logger)
    {
        _environment = environment;
        _logger = logger;
    }

    public async Task<OcrScanResponse> ProcessReceiptAsync(IFormFile file, string receiptType)
    {
        var result = new OcrScanResponse();

        try
        {
            var tempPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}{Path.GetExtension(file.FileName)}");
            using (var stream = new FileStream(tempPath, FileMode.Create))
            {
                await file.CopyToAsync(stream);
            }

            try
            {
                var text = await PerformOcr(tempPath);
                result.RawText = text;
                result.ExtractedLines = text.Split('\n').Select(l => l.Trim()).Where(l => !string.IsNullOrEmpty(l)).ToList();

                if (receiptType == "UCB")
                {
                    ParseUcbReceipt(text, result);
                }
                else if (receiptType == "DBBL")
                {
                    ParseDbblReceipt(text, result);
                }
                else if (receiptType == "EBL")
                {
                    ParseEblReceipt(text, result);
                }
                else if (receiptType == "PBL")
                {
                    _logger.LogInformation("PBL OCR raw text:\n{Text}", text);
                    ParsePblReceipt(text, result);
                }
                else
                {
                    ParseGenericReceipt(text, result);
                }

                result.Success = true;
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OCR processing failed");
            result.Success = false;
            result.ErrorMessage = ex.Message;
        }

        return result;
    }

    private async Task<string> PerformOcr(string imagePath)
    {
        string[] tesseractPaths;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            tesseractPaths = new[]
            {
                @"C:\Program Files\Tesseract-OCR\tesseract.exe",
                @"C:\Program Files (x86)\Tesseract-OCR\tesseract.exe",
                Environment.ExpandEnvironmentVariables(@"%ProgramFiles%\Tesseract-OCR\tesseract.exe"),
                "tesseract"
            };
        }
        else
        {
            tesseractPaths = new[]
            {
                "/opt/homebrew/bin/tesseract",
                "/usr/local/bin/tesseract",
                "tesseract"
            };
        }

        string? tesseractCmd = null;
        foreach (var cmd in tesseractPaths)
        {
            if (cmd == "tesseract" || File.Exists(cmd))
            {
                tesseractCmd = cmd;
                break;
            }
        }

        if (string.IsNullOrEmpty(tesseractCmd))
        {
            throw new Exception("Tesseract not found. Please install Tesseract OCR");
        }

        // Output to temp file
        var outputPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}");

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = tesseractCmd,
                Arguments = $"\"{imagePath}\" \"{outputPath}\" -l eng",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            _logger.LogInformation("Running tesseract: {Cmd} {Args}", tesseractCmd, startInfo.Arguments);

            using var process = Process.Start(startInfo);
            if (process != null)
            {
                await process.WaitForExitAsync();

                var error = await process.StandardError.ReadToEndAsync();
                if (!string.IsNullOrEmpty(error))
                {
                    _logger.LogWarning("Tesseract stderr: {Error}", error);
                }
            }

            // Read the output text file
            var resultFile = outputPath + ".txt";
            if (File.Exists(resultFile))
            {
                var text = File.ReadAllText(resultFile);
                File.Delete(resultFile);
                return text;
            }
            else
            {
                throw new Exception("Tesseract failed to generate output");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OCR execution failed");
            throw;
        }
    }

    // Returns the first regex match, or "" when nothing matches — avoids the
    // ArgumentOutOfRangeException that Regex.Matches(...)[0] throws on no match
    // (e.g. scanning a receipt whose layout doesn't fit the selected bank).
    private static string FirstMatch(string text, string pattern, RegexOptions options = RegexOptions.None)
    {
        var match = Regex.Match(text, pattern, options);
        return match.Success ? match.Value : string.Empty;
    }

    private static decimal ParseAmount(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return 0;
        }

        var cleaned = value.Replace(",", "");
        return decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount)
            ? amount
            : 0;
    }

    private void ParseUcbReceipt(string text, OcrScanResponse result)
    {
        result.Amount = ParseAmount(FirstMatch(text, @"(?<=Amount Paid\s)\d+(\.\d+)?(?=\sBDT)"));
        result.TransactionId = FirstMatch(text, @"(?<=Transaction ID\s)[A-Z0-9]+");

        var dateMatch = Regex.Match(text, @"(\d{1,2}[-]\d{1,2}[-]\d{2,4})", RegexOptions.IgnoreCase);
        result.TransactionDate = dateMatch.Success ? ParseDate(dateMatch.Groups[1].Value) ?? string.Empty : string.Empty;

        result.TransferFrom = FirstMatch(text, @"(?<=Source Account\s)\d+");
        result.TransferTo = FirstMatch(text, @"(?<=Account\s)\d+");

        var npsb = FirstMatch(text, @"\bNPSB\b");
        result.Remarks = !string.IsNullOrEmpty(npsb) ? "Transfer with : " + npsb : string.Empty;
    }

    private void ParseDbblReceipt(string text, OcrScanResponse result)
    {
        // DBBL "Total Payment BDT" layout; fall back to the "Amount ... BDT" /
        // "BDT <n>" wording used on the newer NexusPay NPSB transfer memo.
        var amount = FirstMatch(text, @"(?<=Total Payment BDT\s)[\d,]+(\.\d+)?");
        if (string.IsNullOrEmpty(amount))
        {
            amount = FirstMatch(text, @"(?<=Amount\D{0,6})[\d,]+\.\d{2}");
        }
        if (string.IsNullOrEmpty(amount))
        {
            amount = FirstMatch(text, @"(?<=BDT\s*)[\d,]+(\.\d+)?");
        }
        result.Amount = ParseAmount(amount);

        result.TransactionId = FirstMatch(text, @"LID[A-Z0-9]+");

        var dateMatch = Regex.Match(text, @"(\d{1,2}[-](?:jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)[a-z]*[-]\d{2,4})", RegexOptions.IgnoreCase);
        result.TransactionDate = dateMatch.Success ? ParseDate(dateMatch.Groups[1].Value) ?? string.Empty : string.Empty;

        result.TransferFrom = FirstMatch(text, @"(?<=NexusPay ID\s)\d+");
        result.TransferTo = FirstMatch(text, @"(?<=Card/Account\s)\d+");

        var rValue = FirstMatch(text, @"(?<=\()[A-Za-z]+(?=\))");
        result.Remarks = !string.IsNullOrEmpty(rValue) ? "Transfer with : " + rValue : string.Empty;
    }

    private void ParsePblReceiptApply(string text, OcrScanResponse result)
    {
        var textLower = text.ToLower();

        decimal extractedAmount = 0;
        string? extractedDate = null;
        string? TransferFrom = null;
        string? TransferTo = null;
        string? transactionId = null;

        if (extractedAmount == 0)
        {
            extractedAmount = ParseAmount(FirstMatch(text, @"(?<=BDT\s)[\d,]+(\.\d+)?"));
        }
        if (string.IsNullOrEmpty(transactionId))
        {
            var txMatch = System.Text.RegularExpressions.Regex.Match(
                text,
                @"(?i)(?:Transaction\s*ID|Txn\s*ID|TID)\s*[:\-]?\s*([A-Za-z0-9\-]+)");
            if (txMatch.Success)
            {
                transactionId = txMatch.Groups[1].Value;
            }
            else
            {
                transactionId = "Not Found";
            }
        }

        var dateMatch = System.Text.RegularExpressions.Regex.Match(text, @"\d{2}-[A-Za-z]{3}-\d{4}(\s+\d{2}:\d{2}:\d{2}\s+(AM|PM))?");
        if (dateMatch.Success)
        {
            var dateText = dateMatch.Value.Trim();
            var formats = new[] { "dd-MMM-yyyy", "dd-MMM-yyyy hh:mm:ss tt" };
            if (DateTime.TryParseExact(dateText, formats, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var dt))
            {
                extractedDate = dt.ToString("yy-MM-dd");
            }
        }

        if (string.IsNullOrEmpty(TransferFrom))
        {
            var senderMatch = System.Text.RegularExpressions.Regex.Match(text, @"(?i)Sender[^\r\n]*");
            if (senderMatch.Success)
            {
                var line = System.Text.RegularExpressions.Regex.Replace(senderMatch.Value, @"\s", "");
                var mask = System.Text.RegularExpressions.Regex.Match(line, @"[0-9\*＊]{4,}");
                if (mask.Success)
                {
                    TransferFrom = mask.Value.Replace('＊', '*');
                }
            }
            else
            {
                var tFrom = System.Text.RegularExpressions.Regex.Match(text, @"\b\d{15}\b").Value;
                TransferFrom = !string.IsNullOrEmpty(tFrom) ? $"{tFrom}" : null;
            }
        }

        if (string.IsNullOrEmpty(TransferTo))
        {
            TransferTo = FirstMatch(text, @"(?<=No\.)\d+");
        }

        result.Amount = extractedAmount;
        result.TransactionDate = extractedDate ?? string.Empty;
        result.TransferFrom = TransferFrom ?? string.Empty;
        result.TransferTo = TransferTo ?? string.Empty;
        result.TransactionId = transactionId ?? string.Empty;
    }
    private void ParseEblReceipt(string text, OcrScanResponse result)
    {

        result.Amount = ParseAmount(FirstMatch(text, @"(?<=BDT\s)[\d,]+(\.\d+)?"));
        result.TransactionId = FirstMatch(text, @"(?<=REF:\s*)\d+");

        var dateMatch = Regex.Match(text, @"(\d{1,2}[-](?:jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)[a-z]*[-]\d{2,4})", RegexOptions.IgnoreCase);
        result.TransactionDate = dateMatch.Success ? ParseDate(dateMatch.Groups[1].Value) ?? string.Empty : string.Empty;

        result.TransferFrom = FirstMatch(text, @"(?<=Acc\s)\d+\*+\d+");
        result.TransferTo = FirstMatch(text, @"(?<=No\.)\d+");

        var rValue = FirstMatch(text, @"\bBEFTN\b");
        result.Remarks = !string.IsNullOrEmpty(rValue) ? "Transfer with : " + rValue : string.Empty;
    }
    private void ParsePblReceipt(string text, OcrScanResponse result)
    {
        ParsePblReceiptApply(text, result);
    }

    private void ParseGenericReceipt(string text, OcrScanResponse result)
    {
        var numbers = Regex.Matches(text, @"(\d+)")
            .Select(m => decimal.TryParse(m.Value, out var n) ? n : 0)
            .Where(n => n > 100 && n < 10000000)
            .ToList();

        if (numbers.Any())
        {
            result.Amount = numbers.Max();
        }
    }

    private string? ParseDate(string dateStr)
    {
        try
        {
            var months = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "jan", "01" }, { "feb", "02" }, { "mar", "03" }, { "apr", "04" },
                { "may", "05" }, { "jun", "06" }, { "jul", "07" }, { "aug", "08" },
                { "sep", "09" }, { "oct", "10" }, { "nov", "11" }, { "dec", "12" }
            };

            var match = System.Text.RegularExpressions.Regex.Match(dateStr, @"(\d{1,2})[-](\d{1,2})[-](\d{2,4})");
            if (match.Success)
            {
                var day = match.Groups[1].Value.PadLeft(2, '0');
                var month = match.Groups[2].Value.PadLeft(2, '0');
                var year = match.Groups[3].Value;
                if (year.Length == 2) year = "20" + year;
                return $"{year}-{month}-{day}";
            }

            match = System.Text.RegularExpressions.Regex.Match(dateStr, @"(\d{1,2})[-]([a-z]+)[-](\d{2,4})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (match.Success)
            {
                var day = match.Groups[1].Value.PadLeft(2, '0');
                var monthKey = match.Groups[2].Value.ToLower();
                var month = months.GetValueOrDefault(monthKey.Substring(0, 3), "01");
                var year = match.Groups[3].Value;
                return $"{year}-{month}-{day}";
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Date parsing failed for: {DateStr}", dateStr);
        }

        return null;
    }
}