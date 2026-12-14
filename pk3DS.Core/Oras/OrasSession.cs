using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace pk3DS.Core.Oras;

/// <summary>
/// Edits are local to a single opened archive. A second export includes all edits,
/// including those already exported. The original GARC is never opened for writing.
/// </summary>
public sealed class OrasSession(string path) : IDisposable
{
    private readonly OrasArchive archive = new(path);
    private readonly Dictionary<int, byte[]> changed = [];
    private int revision, savedRevision;

    public bool Unsaved => revision != savedRevision && changed.Count != 0;
    public IEnumerable<int> Changes => changed.Keys.Order();
    public int ChangeCount => changed.Count;
    public int SpeciesLimit => archive.SpeciesLimit;

    public (int FirstModel, int Count, byte Flags) Species(int species) => archive.GetSpecies(species);
    public void Dispose() => archive.Dispose();

    private byte[] Read(int index) => changed.TryGetValue(index, out var value) ? value : archive.Read(index);

    public byte[][] Sections(int index) => OhanaPackage.Unpack(Read(index));

    public OrasMotion[] Motions(int first, int slot)
    {
        if (first < 3 || (first - 3) % 8 != 0 || slot is < 4 or > 7)
            throw new ArgumentOutOfRangeException(nameof(slot));
        return OrasPlayback.ReadClips(Read(checked(first + slot)));
    }

    public void Replace(int index, int section, byte[] bch)
    {
        if (index < 3 || bch.Length > 64 * 1024 * 1024)
            throw new InvalidDataException("Invalid model resource or size.");
        var old = Read(index);
        var next = OhanaPackage.Replace(old, section, bch);
        if (next.AsSpan().SequenceEqual(old))
            return;
        // Reject imports that cannot be read back, including a wrong resource slot.
        var reopened = OhanaPackage.Unpack(next)[section];
        if (!reopened.AsSpan().StartsWith(bch))
            throw new InvalidDataException("The new section failed verification.");
        switch ((index - 3) % 8)
        {
            case 0 when OrasMesh.Decode(reopened).Length == 0:
                throw new InvalidDataException("This model has no supported visible geometry.");
            case 1 or 2 or 3 when OrasTexture.Decode(reopened).Length == 0:
                throw new InvalidDataException("This BCH contains no textures.");
        }
        if (next.AsSpan().SequenceEqual(archive.Read(index)))
            changed.Remove(index);
        else
            changed[index] = next;
        revision++;
    }

    public void Revert(int index)
    {
        if (changed.Remove(index))
            revision++;
    }

    public byte[] Preview(int first, int palette, int animation)
    {
        if (first < 3 || (first - 3) % 8 != 0 || palette is < 1 or > 3 ||
            (animation != 0 && animation is < 4 or > 7))
            throw new ArgumentOutOfRangeException(nameof(first));
        var model = Read(first);
        var texture = Read(first + palette);
        if (OhanaPackage.Unpack(model).Length == 0 || OhanaPackage.Unpack(texture).Length == 0)
            throw new InvalidDataException("A model and the selected textures are required.");
        if (animation == 0)
            return OhanaPackage.Preview(model, texture);
        var motion = Read(first + animation);
        if (OhanaPackage.Unpack(motion).Length == 0)
            throw new InvalidDataException("No BCH animation found here. Try the model-only option.");
        return OhanaPackage.Preview(model, texture, motion);
    }

    public void Export(string destination)
    {
        if (changed.Count == 0)
            throw new InvalidOperationException("There are no model changes to export.");
        string folder = Path.GetDirectoryName(Path.GetFullPath(destination))!;
        Directory.CreateDirectory(folder);
        string staging = Path.Combine(folder, Path.GetRandomFileName());
        archive.Export(staging, changed);
        try
        {
            using (var check = new OrasArchive(staging))
            {
                if (check.FileCount != archive.FileCount)
                    throw new InvalidDataException("The exported archive has a different number of files.");
                foreach (var (index, bytes) in changed)
                    if (!check.Read(index).AsSpan().SequenceEqual(bytes))
                        throw new InvalidDataException($"Member {index} failed verification.");
            }
            File.Move(staging, destination, false);
            savedRevision = revision;
        }
        finally
        {
            File.Delete(staging);
        }
    }
}
