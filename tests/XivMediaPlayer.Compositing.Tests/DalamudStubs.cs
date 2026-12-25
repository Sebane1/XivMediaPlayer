// Minimal stubs for the Dalamud types that ImageTextureCache/ImageUrlUtility reference.
// They mirror the real API surface used by the plugin sources so those files compile
// unchanged in this test assembly; the real assemblies come from the Dalamud dev hooks
// at game runtime.

using System;

namespace Dalamud.Bindings.ImGui
{
    public struct ImTextureID
    {
        public nint Pointer;

        public ImTextureID(nint pointer)
        {
            Pointer = pointer;
        }
    }
}

namespace Dalamud.Interface.Textures
{
    public sealed class RawImageSpecification
    {
        public RawImageSpecification(int width, int height, int channels)
        {
            Width = width;
            Height = height;
            Channels = channels;
        }

        public int Width { get; }

        public int Height { get; }

        public int Channels { get; }

        public static RawImageSpecification Bgra32(int width, int height) => new(width, height, 4);
    }
}

namespace Dalamud.Interface.Textures.TextureWraps
{
    public interface IDalamudTextureWrap : IDisposable
    {
        Dalamud.Bindings.ImGui.ImTextureID Handle { get; }

        int Width { get; }

        int Height { get; }
    }
}

namespace Dalamud.Plugin.Services
{
    public interface ITextureProvider
    {
        Dalamud.Interface.Textures.TextureWraps.IDalamudTextureWrap? CreateFromRaw(
            Dalamud.Interface.Textures.RawImageSpecification specification,
            byte[] rawData);
    }

    public interface IPluginLog
    {
        void Debug(string message);

        void Debug(Exception exception, string message);

        void Info(string message);

        void Info(Exception exception, string message);

        void Warning(string message);

        void Warning(Exception exception, string message);

        void Error(string message);

        void Error(Exception exception, string message);
    }
}
