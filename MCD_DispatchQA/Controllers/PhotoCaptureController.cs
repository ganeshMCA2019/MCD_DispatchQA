using MCD_DispatchQA.Models;
using Microsoft.AspNetCore.Mvc;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Mail;
using System.Text;
using Tesseract;
using Tesseract.Interop;

namespace MCD_DispatchQA.Controllers
{
    public class PhotoCaptureController : Controller
    {
        private readonly IWebHostEnvironment _env;
        private readonly IConfiguration _config;
        private readonly string _uploadFolder;
        private readonly string _logFolder;

        // Demo Work Orders & Containers
        private static readonly List<WorkOrder> WorkOrders = new()
        {
            new WorkOrder { Id = 1, Name = "WO-1001" },
            new WorkOrder { Id = 2, Name = "WO-1002" }
        };
        private static readonly List<Container> Containers = new()
        {
            new Container { Id = 1, Number = "CONT-A1", WorkOrderId = 1 },
            new Container { Id = 2, Number = "CONT-A2", WorkOrderId = 1 },
            new Container { Id = 3, Number = "CONT-B1", WorkOrderId = 2 }
        };

        // Headline mapping for each photo index
        private static readonly Dictionary<int, string> PhotoHeadlines = new()
        {
            { 1, "Empty Container" },
            { 2, "Container Number" },
            { 3, "Half-Filled Container" },
            { 4, "Full Container" },
            { 5, "Doors Closed (Both)" },
            { 6, "Container Seals (Both)" },
            { 7, "Single RFID Seal" },
            { 8, "Single Seal Shipping Line" }
        };

        public PhotoCaptureController(IWebHostEnvironment env, IConfiguration config)
        {
            _env = env;
            _config = config;
            _uploadFolder = Path.Combine(_env.WebRootPath, "uploads");
            Directory.CreateDirectory(_uploadFolder);
            _logFolder = Path.Combine(_env.WebRootPath, "logs");
            Directory.CreateDirectory(_logFolder);
        }

        public IActionResult Index() => View();

        [HttpGet]
        public IActionResult GetWorkOrders() => Json(WorkOrders);

        [HttpGet]
        public IActionResult GetContainers(int workOrderId)
        {
            var list = Containers.Where(c => c.WorkOrderId == workOrderId).ToList();
            return Json(list);
        }

        [HttpPost]
        public async Task<IActionResult> UploadPhoto(int photoIndex)
        {
            var file = Request.Form.Files.FirstOrDefault();
            if (file == null)
                return Json(new { success = false, error = "No file uploaded" });
            try
            {
                var fileName = $"photo_{photoIndex}_{Guid.NewGuid()}{Path.GetExtension(file.FileName)}";
                var filePath = Path.Combine(_uploadFolder, fileName);
                await using var stream = new FileStream(filePath, FileMode.Create);
                await file.CopyToAsync(stream);
                return Json(new { success = true, fileName });
            }
            catch (Exception ex)
            {
                LogError(ex, nameof(UploadPhoto));
                return Json(new { success = false, error = ex.Message });
            }
        }

        [HttpPost]
        public IActionResult ValidateContainerImageOcr(string fileName)
        {
            try
            {
                var imagePath = Path.Combine(_uploadFolder, fileName);
                if (!System.IO.File.Exists(imagePath))
                    return Json(new { success = false, error = "Image not found" });

                var tessDataPath = Path.Combine(_env.WebRootPath, "tessdata");
                if (!Directory.Exists(tessDataPath))
                    return Json(new { success = false, error = "tessdata folder missing" });

                using var engine = new TesseractEngine(tessDataPath, "eng", EngineMode.Default);
                using var pix = Pix.LoadFromFile(imagePath);
                using var page = engine.Process(pix, PageSegmentationMode.SingleLine);
                string ocrText = page.GetText()?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(ocrText))
                    return Json(new { success = false, error = "No text detected. Please retake photo clearly." });

                return Json(new { success = true, ocrText });
            }
            catch (Exception ex)
            {
                LogError(ex, nameof(ValidateContainerImageOcr));
                return Json(new { success = false, error = "OCR processing failed" });
            }
        }

        private string ResizeAndCompressImage(string originalPath, int maxWidth = 1024, int quality = 75)
        {
            var compressedFolder = Path.Combine(_uploadFolder, "compressed");
            Directory.CreateDirectory(compressedFolder);
            var fileName = Path.GetFileNameWithoutExtension(originalPath) + "_compressed.jpg";
            var outputPath = Path.Combine(compressedFolder, fileName);
            using var originalImage = System.Drawing.Image.FromFile(originalPath);
            int newWidth = originalImage.Width;
            int newHeight = originalImage.Height;
            if (originalImage.Width > maxWidth)
            {
                newWidth = maxWidth;
                newHeight = (int)((float)originalImage.Height / originalImage.Width * maxWidth);
            }
            using var bitmap = new Bitmap(originalImage, newWidth, newHeight);
            var qualityParam = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
            var jpegCodec = ImageCodecInfo.GetImageDecoders()
                .FirstOrDefault(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
            var encoderParams = new EncoderParameters(1);
            encoderParams.Param[0] = qualityParam;
            bitmap.Save(outputPath, jpegCodec, encoderParams);
            return outputPath;
        }

        [HttpPost]
        public IActionResult GeneratePdf(List<string> photoFiles, string selectedWorkOrder, string containerNumber)
        {
            if (photoFiles == null || photoFiles.Count < 5)
                return Json(new { success = false, error = "At least 5 photos are required to generate PDF" });
            try
            {
                QuestPDF.Settings.License = LicenseType.Community;

                var last5Files = photoFiles.Skip(Math.Max(0, photoFiles.Count - 5)).Take(5).ToList();
                var fullImagePaths = last5Files.Select(f => Path.Combine(_uploadFolder, f)).ToList();
                var compressedImages = fullImagePaths.Select(path => ResizeAndCompressImage(path, 1200, 80)).ToList();

                var safeWO = string.IsNullOrWhiteSpace(selectedWorkOrder) ? "WO" : selectedWorkOrder;
                var safeContainer = string.IsNullOrWhiteSpace(containerNumber) ? "CONT" : containerNumber;
                var timestamp = DateTime.Now.ToString("yyyyMMddHHmmss");
                var pdfFileName = $"{safeWO}_{safeContainer}_{timestamp}.pdf"; // unique for each generate
                var pdfFilePath = Path.Combine(_uploadFolder, pdfFileName);

                var document = Document.Create(container =>
                {
                    container.Page(page =>
                    {
                        page.Margin(10);
                        page.Size(PageSizes.A4);
                        page.Content().Column(col =>
                        {
                            col.Spacing(12);
                            for (int i = 0; i < compressedImages.Count; i++)
                            {
                                int headlineIndex = i + 4;
                                var headline = PhotoHeadlines.ContainsKey(headlineIndex)
                                    ? PhotoHeadlines[headlineIndex]
                                    : $"Photo {headlineIndex}";
                                var imgBytes = System.IO.File.ReadAllBytes(compressedImages[i]);
                                col.Item().Column(innerCol =>
                                {
                                    innerCol.Item().PaddingBottom(10).AlignCenter().Text(headline).Bold().FontSize(12);
                                    innerCol.Item().AlignCenter().Height(200).Image(imgBytes, ImageScaling.FitArea);
                                });
                            }
                        });
                    });
                });
                document.GeneratePdf(pdfFilePath);


                // After PDF generation succeeds
                foreach (var originalPath in fullImagePaths)
                {
                    try
                    {
                        if (System.IO.File.Exists(originalPath))
                        {
                            System.IO.File.Delete(originalPath);
                        }
                    }
                    catch (Exception ex)
                    {
                        LogError(ex, "DeleteOriginalImage");
                        // Optional: continue deleting others even if one fails
                    }
                }

                // 💡 Store ONLY here for email use
                HttpContext.Session.SetString("LastGeneratedPdf", pdfFilePath);

                return Json(new { success = true, pdfPath = "/uploads/" + pdfFileName });
            }
            catch (Exception ex)
            {
                LogError(ex, nameof(GeneratePdf));
                return Json(new { success = false, error = ex.Message });
            }
        }
        [HttpPost]
        public IActionResult GeneratePdf_1(List<string> photoFiles, string selectedWorkOrder, string containerNumber)
        {
            if (photoFiles == null || photoFiles.Count == 0)
                return Json(new { success = false, error = "No photos provided" });
            try
            {
                QuestPDF.Settings.License = LicenseType.Community;

                var fullImagePaths = photoFiles.Select(f => Path.Combine(_uploadFolder, f)).ToList();
                var compressedImages = fullImagePaths.Select(path => ResizeAndCompressImage(path, 1200, 80)).ToList();

                var safeWO = string.IsNullOrWhiteSpace(selectedWorkOrder) ? "WO" : selectedWorkOrder;
                var safeContainer = string.IsNullOrWhiteSpace(containerNumber) ? "CONT" : containerNumber;
                var timestamp = DateTime.Now.ToString("yyyyMMddHHmmss");
                var pdfFileName = $"{safeWO}_{safeContainer}_{timestamp}.pdf";
                var pdfFilePath = Path.Combine(_uploadFolder, pdfFileName);

                var document = Document.Create(container =>
                {
                    container.Page(page =>
                    {
                        page.Margin(10);
                        page.Size(PageSizes.A4);
                        page.Content().Column(col =>
                        {
                            col.Spacing(12);
                            for (int i = 0; i < compressedImages.Count; i++)
                            {
                                int originalIndex = photoFiles.IndexOf(Path.GetFileName(fullImagePaths[i])) + 1;
                                var headline = PhotoHeadlines.ContainsKey(originalIndex)
                                    ? PhotoHeadlines[originalIndex]
                                    : $"Photo {originalIndex}";
                                var imgBytes = System.IO.File.ReadAllBytes(compressedImages[i]);
                                col.Item().Column(innerCol =>
                                {
                                    innerCol.Item().PaddingBottom(10).AlignCenter().Text(headline).Bold().FontSize(12);
                                    innerCol.Item().AlignCenter().Height(240).Image(imgBytes, ImageScaling.FitArea);
                                });
                            }
                        });
                    });
                });
                document.GeneratePdf(pdfFilePath);

                // After PDF generation succeeds
                foreach (var originalPath in fullImagePaths)
                {
                    try
                    {
                        if (System.IO.File.Exists(originalPath))
                        {
                            System.IO.File.Delete(originalPath);
                        }
                    }
                    catch (Exception ex)
                    {
                        LogError(ex, "DeleteOriginalImage");
                        // Optional: continue deleting others even if one fails
                    }
                }
                // ❌ No Session.SetString here — does NOT affect email sending
                return Json(new { success = true, pdfPath = "/uploads/" + pdfFileName });
            }
            catch (Exception ex)
            {
                LogError(ex, nameof(GeneratePdf_1));
                return Json(new { success = false, error = ex.Message });
            }
        }

        [HttpPost]
        public IActionResult SendEmail(string receiverEmail)
        {
            if (string.IsNullOrEmpty(receiverEmail))
                return Json(new { success = false, error = "Receiver email is required" });

            var pdfFilePath = HttpContext.Session.GetString("LastGeneratedPdf");
            if (string.IsNullOrEmpty(pdfFilePath) || !System.IO.File.Exists(pdfFilePath))
                return Json(new { success = false, error = "PDF not found. Generate PDF first." });

            try
            {
                var smtpHost = _config["SmtpSettings:Host"];
                var smtpPort = int.Parse(_config["SmtpSettings:Port"]);
                var enableSsl = bool.Parse(_config["SmtpSettings:EnableSsl"]);
                var smtpUser = _config["SmtpSettings:Username"];
                var smtpPass = _config["SmtpSettings:Password"];
                var fromEmail = _config["SmtpSettings:From"];

                using var message = new MailMessage();
                message.From = new MailAddress(fromEmail);
                message.To.Add(new MailAddress(receiverEmail));
                message.Subject = $"Your Uploaded Photos PDF";
                message.Body = "Please find attached the PDF containing your uploaded photos.";
                message.Attachments.Add(new Attachment(pdfFilePath));

                using var client = new SmtpClient(smtpHost, smtpPort)
                {
                    Credentials = new NetworkCredential(smtpUser, smtpPass),
                    EnableSsl = enableSsl
                };
                client.Send(message);

                return Json(new { success = true });
            }
            catch (Exception ex)
            {
                LogError(ex, nameof(SendEmail));
                return Json(new { success = false, error = ex.Message });
            }
        }

        private void LogError(Exception ex, string context)
        {
            try
            {
                var logFilePath = Path.Combine(_logFolder, "error_log.txt");
                var logEntry = new StringBuilder();
                logEntry.AppendLine("----- Error Occurred -----");
                logEntry.AppendLine($"Timestamp: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                logEntry.AppendLine($"Context: {context}");
                logEntry.AppendLine($"Message: {ex.Message}");
                logEntry.AppendLine($"StackTrace: {ex.StackTrace}");
                logEntry.AppendLine();
                System.IO.File.AppendAllText(logFilePath, logEntry.ToString());
            }
            catch
            {
                // Ignore logging failure
            }
        }
    }
}
