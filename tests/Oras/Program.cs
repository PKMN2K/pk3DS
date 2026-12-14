using System;
using System.IO;
using System.Linq;
using pk3DS.Core.CTR;
using pk3DS.Core.Oras;

ArchiveChecks.Run();
PackageChecks.Run();
MeshChecks.Run();
TextureChecks.Run();
RasterChecks.Run();
MotionChecks.Run();
VisibilityChecks.Run();
GfMotionChecks.Run();

var work = Directory.CreateTempSubdirectory("oras-tests-");
try
{
    string file = Path.Combine(work.FullName, "original");
    var model = Mini.PackMini([MeshChecks.MakeModel()], "PC");
    var tex = Mini.PackMini([TextureChecks.MakeTexture()], "PT");
    ArchiveChecks.MakeArchive(file, model, tex);
    var before = File.ReadAllBytes(file);
    using var session = new OrasSession(file);
    int first = OrasArchive.FirstMember(session.Species(1).FirstModel);
    var geometry = OrasMesh.Decode(session.Sections(first).Single());
    var bch = session.Sections(first + 2).Single();
    var texture = OrasTexture.Decode(bch).Single();
    var pixels = Enumerable.Repeat(unchecked((int)0xFF189369), texture.Width * texture.Height).ToArray();
    session.Replace(first + 2, 0, texture.Replace(bch, pixels));
    Check(session.Unsaved && session.Changes.Single() == first + 2);
    var preview = OhanaPackage.Unpack(session.Preview(first, 2, 0));
    var shiny = OrasTexture.Decode(preview[1]).Single();
    Check(geometry.Length != 0 && geometry[0].Texture == shiny.Name && shiny.Pixels.SequenceEqual(pixels));
    var surfaces = geometry.Select(m => new OrasRasterizer.Surface(m.Positions, m.UV, m.Indices, shiny.Pixels, shiny.Width, shiny.Height)).ToArray();
    var frame = new OrasRasterizer(surfaces).Render(192, 192, 0.2f);
    Check(frame.Any(c => c != 0) && frame.Any(c => c == 0));
    string output = Path.Combine(work.FullName, "romfs", "a", "0", "0", "8");
    session.Export(output);
    Check(!session.Unsaved && File.ReadAllBytes(file).SequenceEqual(before));
    using var reopened = new OrasSession(output);
    Check(reopened.Sections(first + 1).Single().SequenceEqual(bch));
    Check(OrasTexture.Decode(reopened.Sections(first + 2).Single()).Single().Pixels.SequenceEqual(pixels));
    try { session.Export(file); throw new Exception("Source overwrite was accepted"); }
    catch (IOException) { }
    session.Revert(first + 2);
    Check(!session.Unsaved && session.ChangeCount == 0 && session.Sections(first + 2).Single().SequenceEqual(bch));
    Console.WriteLine("Passed GARC, Ohana package, mesh, texture, rasterizer and full edit/export/reopen checks.");
}
finally { work.Delete(true); }

static void Check(bool ok)
{
    if (!ok) throw new Exception("Integration check failed.");
}
