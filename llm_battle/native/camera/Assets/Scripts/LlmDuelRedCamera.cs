using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Rendering;

namespace DGRobotWar.RosterPreview
{
    internal sealed class LlmDuelRedCamera : IDisposable
    {
        readonly string _directory;
        readonly ArenaRuntime _arena;
        readonly LlmDuelArenaCameraGeometry _geometry;
        readonly Camera _camera;
        readonly int _pid;
        RenderTexture _target;
        Texture2D _pixels;
        byte[] _raw;
        Task<EncodedFrame> _encoding;
        RedFrame _pending;
        long _sequence;
        double _nextFrame;
        string _lastError;

        internal LlmDuelRedCamera(string directory, ArenaRuntime arena, Camera blueCamera, int pid)
        {
            _directory = directory;
            _arena = arena;
            _pid = pid;
            _geometry = arena.GetComponent<LlmDuelArenaCameraGeometry>();
            if (_geometry == null) throw new InvalidOperationException("The Player was built without the red arena camera geometry");
            var cameraObject = new GameObject("LLM Duel red arena camera");
            cameraObject.transform.SetParent(blueCamera.transform.parent, false);
            _camera = cameraObject.AddComponent<Camera>();
            _camera.CopyFrom(blueCamera);
            _camera.enabled = false;
            _camera.targetTexture = null;
        }

        internal void Tick(WarsBattleRuntime wars, int width, int height, double fps, int quality)
        {
            try {
                double now = Time.realtimeSinceStartupAsDouble;
                if (_encoding != null && !_encoding.IsCompleted) return;
                bool scoped = wars != null && wars.Engaged && wars.RoundReady && wars.Red != null;
                if (_encoding == null && (!scoped || now + .0005 < _nextFrame)) return;
                var scope = scoped ? wars.Snapshot() : null;
                if (_encoding != null) {
                    var encoding = _encoding;
                    var pending = _pending;
                    _encoding = null;
                    _pending = null;
                    var frame = encoding.GetAwaiter().GetResult();
                    if (SameScope(pending, scope)) Publish(pending, frame);
                }
                if (scope == null || now + .0005 < _nextFrame) return;
                _nextFrame += 1 / fps;
                if (_nextFrame <= now - 1 / fps || _nextFrame > now + 1 / fps) _nextFrame = now + 1 / fps;
                Capture(scope, width, height, quality);
                _lastError = null;
            } catch (Exception error) {
                if (_lastError != error.Message) Debug.LogWarning("Red duel camera rejected a frame: " + error.Message);
                _lastError = error.Message;
            }
        }

        static bool SameScope(RedFrame frame, WarsSnapshot scope) => frame != null && scope != null
            && frame.robot_id == scope.red_robot_id && frame.match_id == scope.match_id
            && frame.round_id == scope.round_id && frame.round_revision == scope.round_revision
            && frame.selection_revision == scope.selection_revision && frame.revision == scope.revision;

        void Capture(WarsSnapshot scope, int width, int height, int quality)
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                throw new InvalidOperationException("An actual graphics device is required for the red camera");
            if (_target == null || _target.width != width || _target.height != height) {
                ReleaseTextures();
                _target = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32);
                _target.Create();
                _pixels = new Texture2D(width, height, TextureFormat.RGB24, false);
                _raw = new byte[width * height * 3];
            }
            _geometry.Frame(_camera, _arena, width / (float)height);
            RenderTexture active = RenderTexture.active;
            double capturedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
            try {
                _camera.targetTexture = _target;
                _geometry.Render(_camera);
                RenderTexture.active = _target;
                _pixels.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                _pixels.GetRawTextureData<byte>().CopyTo(_raw);
            } finally {
                _camera.targetTexture = null;
                RenderTexture.active = active;
            }
            _pending = new RedFrame {
                pid = _pid, width = width, height = height, robot_id = scope.red_robot_id,
                match_id = scope.match_id, round_id = scope.round_id, round_revision = scope.round_revision,
                revision = scope.revision, selection_revision = scope.selection_revision,
                updated_at = capturedAt, sequence = _sequence + 1
            };
            byte[] pixels = _raw;
            var format = _pixels.graphicsFormat;
            _encoding = Task.Run(() => {
                byte[] jpeg = ImageConversion.EncodeArrayToJPG(pixels, format, (uint)width, (uint)height, 0, quality);
                if (jpeg == null || jpeg.Length == 0) throw new InvalidDataException("Red duel JPEG is empty");
                using (var sha = SHA256.Create()) {
                    return new EncodedFrame { Jpeg = jpeg, Digest = BitConverter.ToString(sha.ComputeHash(jpeg)).Replace("-", "").ToLowerInvariant() };
                }
            });
        }

        void Publish(RedFrame metadata, EncodedFrame frame)
        {
            metadata.jpeg_file = "llm_red_frame_" + (metadata.sequence % 2) + ".jpg";
            metadata.jpeg_bytes = frame.Jpeg.Length;
            metadata.jpeg_sha256 = frame.Digest;
            Write(metadata.jpeg_file, frame.Jpeg);
            Write("llm_red_frame.json", Encoding.UTF8.GetBytes(JsonUtility.ToJson(metadata)));
            _sequence = metadata.sequence;
        }

        void Write(string name, byte[] bytes)
        {
            string path = Path.Combine(_directory, name);
            string temporary = path + ".player." + _pid + ".tmp";
            File.WriteAllBytes(temporary, bytes);
            if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
        }

        void ReleaseTextures()
        {
            if (_target != null) {
                _target.Release();
                UnityEngine.Object.Destroy(_target);
                _target = null;
            }
            if (_pixels != null) {
                UnityEngine.Object.Destroy(_pixels);
                _pixels = null;
            }
            _raw = null;
        }

        public void Dispose()
        {
            ReleaseTextures();
            if (_camera != null) UnityEngine.Object.Destroy(_camera.gameObject);
        }

        [Serializable]
        sealed class RedFrame
        {
            public int version = 1, pid, width, height, jpeg_bytes;
            public long revision, round_revision, selection_revision, sequence;
            public double updated_at;
            public string side = "red";
            public string robot_id, match_id, round_id, jpeg_sha256, jpeg_file;
        }

        sealed class EncodedFrame
        {
            public byte[] Jpeg;
            public string Digest;
        }
    }
}
