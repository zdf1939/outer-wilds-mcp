using System;
using UnityEngine;

namespace OuterWildsMCP
{
    internal static class GameView
    {
        // Called at the end of a frame. Only read Unity's own composited game surface.
        public static string Capture(int requestedWidth, RenderTexture photo = null)
        {
            byte[] image = CaptureBytes(requestedWidth, photo);
            return image == null ? null : Convert.ToBase64String(image);
        }

        internal static byte[] CaptureBytes(int requestedWidth, RenderTexture photo = null, bool allowDark = false)
        {
            int w = photo ? photo.width : Screen.width, h = photo ? photo.height : Screen.height;
            if (w < 32 || h < 32 || requestedWidth < 320 || requestedWidth > 1440)
                throw new ArgumentOutOfRangeException();
            float scale = Mathf.Min(1f, Mathf.Min(requestedWidth / (float)w, 1080f / h));
            int width = Mathf.Max(1, Mathf.RoundToInt(w * scale));
            int height = Mathf.Max(1, Mathf.RoundToInt(h * scale));
            var previous = RenderTexture.active;
            RenderTexture source = null, target = null;
            Texture2D image = null;
            try
            {
                if (!photo)
                {
                    source = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32);
                    ScreenCapture.CaptureScreenshotIntoRenderTexture(source);
                }
                target = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32);
                if (photo) Graphics.Blit(photo, target);
                else if (SystemInfo.graphicsUVStartsAtTop)
                    Graphics.Blit(source, target, new Vector2(1, -1), new Vector2(0, 1));
                else Graphics.Blit(source, target);
                RenderTexture.active = target;
                image = new Texture2D(width, height, TextureFormat.RGB24, false);
                image.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                image.Apply(false, false);
                // A minimized/back-buffer transition can produce a uniform frame.
                var first = image.GetPixel(0, 0);
                bool usable = false;
                for (int y = 0; y < height && !usable; y += Mathf.Max(1, height / 24))
                    for (int x = 0; x < width; x += Mathf.Max(1, width / 32))
                    {
                        var delta = image.GetPixel(x, y) - first;
                        if (Mathf.Abs(delta.r) + Mathf.Abs(delta.g) + Mathf.Abs(delta.b) > 0.04f)
                        {
                            usable = true;
                            break;
                        }
                    }
                if (!usable && !photo && !allowDark) return null;
                return image.EncodeToJPG(85);
            }
            finally
            {
                RenderTexture.active = previous;
                if (image) UnityEngine.Object.Destroy(image);
                if (target) RenderTexture.ReleaseTemporary(target);
                if (source) RenderTexture.ReleaseTemporary(source);
            }
        }
    }
}
