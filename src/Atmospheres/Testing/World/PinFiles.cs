using System;
using System.IO;
using System.Text;

namespace ReDefinition.Atmospheres
{
    // Arrays of a capture as NumPy files (format 1.0, '<f4'): S0Capture writes them, the player's replay and Python read them.
    internal static class PinFiles
    {
        internal static void WriteFloat32(string path, int height, int width, int channels, float[] data)
        {
            if (data.Length != height * width * channels) throw new ArgumentException("the data has " + data.Length + " values, not " + height + " x " + width + " x " + channels);
            string shape = channels > 1 ? "(" + height + ", " + width + ", " + channels + ")" : "(" + height + ", " + width + ")";
            string header = "{'descr': '<f4', 'fortran_order': False, 'shape': " + shape + ", }";
            // The header is padded with spaces so that magic (6) + version (2) + length (2) + header + newline is a multiple of 64 (the format's alignment).
            int total = 10 + header.Length + 1;
            header = header + new string(' ', (64 - total % 64) % 64) + "\n";
            var bytes = new byte[data.Length * 4];
            Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(new byte[] { 0x93, (byte)'N', (byte)'U', (byte)'M', (byte)'P', (byte)'Y', 1, 0 });
                writer.Write((ushort)header.Length);
                writer.Write(Encoding.ASCII.GetBytes(header));
                writer.Write(bytes);
            }
        }

        // The values of a file WriteFloat32 wrote (format 1.0, '<f4'): the floats after the header, in the file's order.
        internal static float[] ReadFloat32(string path)
        {
            byte[] all = File.ReadAllBytes(path);
            if (all.Length < 10 || all[0] != 0x93 || all[1] != (byte)'N' || all[6] != 1) throw new InvalidDataException(path + " is not a NumPy 1.0 file");
            int start = 10 + (all[8] | all[9] << 8);
            var data = new float[(all.Length - start) / 4];
            Buffer.BlockCopy(all, start, data, 0, data.Length * 4);
            return data;
        }
    }
}
