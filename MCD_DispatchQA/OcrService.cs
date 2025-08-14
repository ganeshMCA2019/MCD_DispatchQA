using Tesseract;

namespace MCD_DispatchQA
{
    public class OcrService
    {
        private readonly string _tessDataPath;

        public OcrService(IWebHostEnvironment env)
        {
            _tessDataPath = Path.Combine(env.ContentRootPath, "tessdata");
        }

        public string ExtractText(string imagePath)
        {
            using var engine = new TesseractEngine(_tessDataPath, "eng", EngineMode.Default);
            using var img = Pix.LoadFromFile(imagePath);
            using var page = engine.Process(img);
            return page.GetText().Trim();
        }
    }
}
