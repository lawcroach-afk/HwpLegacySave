using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HwpSaveHook.Launcher;
using HwpSaveHook.Launcher.Discovery;
using HwpSaveHook.Launcher.Execution;
using HwpSaveHook.Launcher.Inspection;
using HwpSaveHook.Launcher.Platform;
using HwpSaveHook.Launcher.Update;

namespace HwpSaveHook.Launcher.Tests;

/// <summary>저장 파일 형식 확인 (원본 Program.cs 1154-1328에서 분리).</summary>
internal static class FileInspectionTests
{
    public static async Task RunAsync(TestHarness h)
    {
        // --- 저장 파일 형식 확인 ---
        {
            string dir = h.NewTempDir();
            try
            {
                string hwp = Path.Combine(dir, "saved.hwp");
                File.WriteAllBytes(hwp, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0x00]);
                h.Check("savedfile: a truncated file with CFB magic is rejected",
                    SavedFileInspector.Inspect(hwp).Kind == SavedFileKind.Unknown);

                byte[] header = new byte[256];
                Encoding.ASCII.GetBytes("HWP Document File").CopyTo(header, 0);
                header[35] = 5;
                string compound(string name, byte[] fileHeader, byte[]? docInfo)
                {
                    string path = Path.Combine(dir, name);
                    CompoundFileFixture.Create(path, fileHeader, docInfo);
                    return path;
                }

                string valid = compound("valid.hwp", header, [1]);
                h.Check("savedfile: a real CFB with HWP 5 streams qualifies",
                    SavedFileInspector.Inspect(valid).Kind == SavedFileKind.HwpCandidate);
                using (var writer = new FileStream(valid, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                {
                    SavedFileCheck locked = SavedFileInspector.Inspect(valid);
                    h.Check("savedfile: write-locked HWP asks the user to close the document",
                        locked.Kind == SavedFileKind.Unknown && locked.Note.Contains("닫은 뒤"));
                }
                string missingInfo = compound("missing-doc-info.hwp", header, null);
                h.Check("savedfile: a real CFB without DocInfo is rejected",
                    SavedFileInspector.Inspect(missingInfo).Kind == SavedFileKind.Unknown);
                h.Check("savedfile: a real CFB with empty DocInfo is rejected",
                    SavedFileInspector.Inspect(compound("empty-doc-info.hwp", header, [])).Kind == SavedFileKind.Unknown);
                byte[] badVersion = (byte[])header.Clone();
                badVersion[35] = 4;
                h.Check("savedfile: a real CFB with a non-HWP5 version is rejected",
                    SavedFileInspector.Inspect(compound("bad-version.hwp", badVersion, [1])).Kind == SavedFileKind.Unknown);
                byte[] wrongSignature = (byte[])header.Clone();
                wrongSignature[0] = (byte)'X';
                h.Check("savedfile: a real CFB with the wrong signature is rejected",
                    SavedFileInspector.Inspect(compound("foreign.hwp", wrongSignature, [1])).Kind == SavedFileKind.Unknown);

                string published = Path.Combine(dir, "변환 결과.hwp");
                void DecodeAndPublish(string encoded)
                {
                    using var decoded = new MemoryStream();
                    HwpxExport.DecodeHwp(encoded, decoded);
                    decoded.Position = 0;
                    HwpxExport.PublishHwp(decoded, published);
                }
                h.Check("export: malformed Base64 leaves no result", !h.Try(() => DecodeAndPublish("invalid%")) &&
                    !File.Exists(published));
                using (var decoded = new MemoryStream())
                {
                    byte[] expectedPayload = RandomNumberGenerator.GetBytes(65_539);
                    HwpxExport.DecodeHwp(Convert.ToBase64String(expectedPayload, Base64FormattingOptions.InsertLineBreaks), decoded);
                    h.Check("export: decodes Base64 across buffer boundaries", decoded.ToArray().SequenceEqual(expectedPayload));
                    h.Check("export: rejects data after a padded block",
                        !h.Try(() => HwpxExport.DecodeHwp(new string('A', 16_380) + "AA==AAAA", decoded)));
                }
                string malformed = Convert.ToBase64String(File.ReadAllBytes(hwp));
                h.Check("export: invalid compound bytes leave no result or temporary file",
                    !h.Try(() => DecodeAndPublish(malformed)) && !File.Exists(published) &&
                    Directory.GetFiles(dir, ".hwp-export-*.tmp").Length == 0);
                byte[] expectedHwp = File.ReadAllBytes(valid);
                string encoded = Convert.ToBase64String(expectedHwp) + "\0\0";
                DecodeAndPublish(encoded);
                h.Check("export: valid HWP data with a BSTR terminator is published unchanged",
                    File.ReadAllBytes(published).SequenceEqual(expectedHwp));
                bool refusedOverwrite = false;
                try { DecodeAndPublish(encoded); }
                catch (IOException) { refusedOverwrite = true; }
                h.Check("export: an existing destination survives the final move",
                    refusedOverwrite && File.ReadAllBytes(published).SequenceEqual(expectedHwp) &&
                    Directory.GetFiles(dir, ".hwp-export-*.tmp").Length == 0);
                string canceledPath = Path.Combine(dir, "canceled.hwp");
                using (var cancelCopy = new CancellationTokenSource())
                using (var payload = new ObservedPayload(expectedHwp, cancelCopy.Cancel))
                {
                    bool canceled = false;
                    try { HwpxExport.PublishHwp(payload, canceledPath, cancelCopy.Token); }
                    catch (OperationCanceledException) { canceled = true; }
                    h.Check("export: cancellation while copying leaves no output or partial file",
                        canceled && !File.Exists(canceledPath) && Directory.GetFiles(dir, ".hwp-export-*.tmp").Length == 0);
                }
                string gate = Directory.CreateDirectory(Path.Combine(dir, "publish-gate-test")).FullName;
                int winners = (await Task.WhenAll(Enumerable.Range(0, 12).Select(_ =>
                    Task.Run(() => HwpxExport.TryClaimPublishGate(gate))))).Count(won => won);
                h.Check("export: cancellation and publication can claim the gate only once", winners == 1);
                using (var payload = new MemoryStream(expectedHwp))
                {
                    bool canceled = false;
                    try
                    {
                        HwpxExport.PublishHwp(payload, canceledPath, beforeMove: () =>
                        {
                            if (!HwpxExport.TryClaimPublishGate(gate)) throw new OperationCanceledException();
                        });
                    }
                    catch (OperationCanceledException) { canceled = true; }
                    h.Check("export: a cancellation claim prevents a late final move and cleans the temporary file",
                        canceled && !File.Exists(canceledPath) && Directory.GetFiles(dir, ".hwp-export-*.tmp").Length == 0);
                }
                string appeared = Path.Combine(dir, "appeared.hwp");
                using (var payload = new ObservedPayload(expectedHwp, () => File.WriteAllText(appeared, "keep")))
                {
                    bool refused = false;
                    try { HwpxExport.PublishHwp(payload, appeared); }
                    catch (IOException) { refused = true; }
                    h.Check("export: destination created during copy is preserved",
                        refused && File.ReadAllText(appeared) == "keep" && Directory.GetFiles(dir, ".hwp-export-*.tmp").Length == 0);
                }

                string hwpx = Path.Combine(dir, "saved.hwpx");
                string exportRoot = Path.Combine(dir, "export-work");
                (string Work, string Partial) CreateExportJob()
                {
                    Guid job = Guid.NewGuid();
                    string work = Path.Combine(exportRoot, job.ToString("N"));
                    Directory.CreateDirectory(work);
                    File.WriteAllText(Path.Combine(work, "lease"), "");
                    File.WriteAllText(Path.Combine(work, "destination"), dir);
                    File.WriteAllText(Path.Combine(work, "document"), "conversion data");
                    string partial = Path.Combine(dir, $".hwp-export-{job:N}.tmp");
                    File.WriteAllText(partial, "partial output");
                    return (work, partial);
                }
                var abandoned = CreateExportJob();
                var active = CreateExportJob();
                using (var activeLease = new FileStream(Path.Combine(active.Work, "lease"), FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    HwpxExport.CleanupAbandonedExports(exportRoot, DateTime.UtcNow);
                    h.Check("export cleanup: recent jobs are preserved", File.Exists(abandoned.Partial));
                    HwpxExport.CleanupAbandonedExports(exportRoot, DateTime.UtcNow.AddDays(2));
                    h.Check("export cleanup: abandoned data is reclaimed without affecting an active job or final output",
                        !Directory.Exists(abandoned.Work) && !File.Exists(abandoned.Partial) &&
                        Directory.Exists(active.Work) && File.Exists(active.Partial) &&
                        File.ReadAllBytes(published).SequenceEqual(expectedHwp));
                }
                using (var zip = ZipFile.Open(hwpx, ZipArchiveMode.Create))
                {
                    using (var writer = new StreamWriter(zip.CreateEntry("mimetype").Open())) writer.Write("application/hwp+zip");
                    using (var writer = new StreamWriter(zip.CreateEntry("Contents/header.xml").Open())) writer.Write("<x/>");
                    using (var writer = new StreamWriter(zip.CreateEntry("Contents/section0.xml").Open())) writer.Write("<x/>");
                }
                h.Check("savedfile: HWPX package is an HWPX candidate",
                    SavedFileInspector.Inspect(hwpx).Kind == SavedFileKind.HwpxCandidate);
                string bomHwpx = Path.Combine(dir, "mime-bom.hwpx");
                File.Copy(hwpx, bomHwpx);
                using (var zip = ZipFile.Open(bomHwpx, ZipArchiveMode.Update))
                {
                    zip.GetEntry("mimetype")!.Delete();
                    using var mime = zip.CreateEntry("mimetype").Open();
                    mime.Write([0xEF, 0xBB, 0xBF, .. Encoding.ASCII.GetBytes("application/hwp+zip")]);
                }
                h.Check("savedfile: a UTF-8 BOM in mimetype is rejected",
                    SavedFileInspector.Inspect(bomHwpx).Kind == SavedFileKind.Unknown);
                using (var zip = ZipFile.Open(hwpx, ZipArchiveMode.Update))
                    zip.CreateEntry("Contents/header.xml");
                h.Check("savedfile: duplicate HWPX streams are rejected",
                    SavedFileInspector.Inspect(hwpx).Kind == SavedFileKind.Unknown);

                string text = Path.Combine(dir, "saved.txt");
                File.WriteAllText(text, "hello");
                h.Check("savedfile: plain text is unknown",
                    SavedFileInspector.Inspect(text).Kind == SavedFileKind.Unknown);
                h.Check("savedfile: missing file is unknown, not fatal",
                    SavedFileInspector.Inspect(Path.Combine(dir, "no-such-file.hwp")).Kind == SavedFileKind.Unknown);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }
    }
}
