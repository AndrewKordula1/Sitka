// MobiParser.cs — reads MOBI / AZW / AZW3 (PalmDB) files with no external
// library, from the format's public structure.
//
// Layout: a PalmDB header (32-byte name, then the record info list), record 0
// holding the PalmDoc header followed by the MOBI header and the EXTH header,
// and records 1..N holding the book's HTML/text, optionally PalmDoc-LZ77
// compressed. All multi-byte integers are big-endian.
// Plain .NET only — no WinUI / Windows.UI types in this file.

using System.Text;
using System.Text.RegularExpressions;

using Sitka.Models;

namespace Sitka.Services;

/// <summary>Parses a MOBI (PalmDB) file into a <see cref="Book"/>.</summary>
public static class MobiParser
{
    /// <summary>Compression type 1 in the PalmDoc header: none.</summary>
    private const ushort CompressionNone = 1;

    /// <summary>Compression type 2 in the PalmDoc header: PalmDoc LZ77.</summary>
    private const ushort CompressionPalmDoc = 2;

    /// <summary>Compression type 17480 in the PalmDoc header: Huffdic.</summary>
    private const ushort CompressionHuffdic = 17480;

    /// <summary>EXTH record type: cover record offset.</summary>
    private const uint ExthCoverOffset = 201;

    /// <summary>EXTH record type: cover record offset (thumbnail variant).</summary>
    private const uint ExthCoverOffsetThumbnail = 203;

    /// <summary>EXTH record type: author.</summary>
    private const uint ExthAuthor = 104;

    /// <summary>EXTH record type: title.</summary>
    private const uint ExthTitle = 503;

    /// <summary>Loads the MOBI at <paramref name="path"/> into a <see cref="Book"/>.</summary>
    /// <exception cref="IOException">Thrown when the file is not a MOBI file or is malformed.</exception>
    /// <exception cref="NotSupportedException">
    /// Thrown for DRM-encrypted MOBI files and for unsupported compression.
    /// </exception>
    public static Task<Book> LoadAsync(string path)
    {
        return Task.Run(() => Load(path));
    }

    private static Book Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 78)
        {
            throw new IOException($"The file '{path}' is too short to be a MOBI file.");
        }

        // ---- PalmDB header ------------------------------------------------
        // 0..31: name, 60..63: type ("BOOK"), 64..67: creator ("MOBI"),
        // 76..77: number of records (UInt16, big-endian).
        var name = Encoding.ASCII.GetString(bytes, 0, 32)
            .TrimEnd('\0', ' ');
        var type = Encoding.ASCII.GetString(bytes, 60, 4);
        var creator = Encoding.ASCII.GetString(bytes, 64, 4);
        if (creator != "MOBI" || type != "BOOK")
        {
            throw new IOException(
                $"The file '{path}' is not a MOBI file (expected PalmDB type 'BOOK' / creator 'MOBI', found '{type}' / '{creator}').");
        }

        var numRecords = ReadUInt16BE(bytes, 76);
        if (numRecords == 0)
        {
            throw new IOException($"The MOBI file '{path}' contains no records.");
        }

        // Record info list: 8 bytes per record starting at offset 78
        // (UInt32 offset, 1 byte attributes, 3 bytes unique ID).
        var recordOffsets = new List<int>(numRecords);
        for (var i = 0; i < numRecords; i++)
        {
            var at = 78 + (i * 8);
            if (at + 4 > bytes.Length)
            {
                throw new IOException($"The MOBI file '{path}' has a truncated record list.");
            }

            recordOffsets.Add((int)ReadUInt32BE(bytes, at));
        }

        byte[] Record(int index)
        {
            var start = recordOffsets[index];
            var end = index + 1 < recordOffsets.Count
                ? recordOffsets[index + 1]
                : bytes.Length;
            if (start < 0 || end < start || end > bytes.Length)
            {
                throw new IOException($"The MOBI file '{path}' has an invalid record {index} offset.");
            }

            return bytes[start..end];
        }

        // ---- Record 0: PalmDoc header, MOBI header, EXTH header ----------
        var record0 = Record(0);
        if (record0.Length < 16)
        {
            throw new IOException($"The MOBI file '{path}' has a truncated PalmDoc header.");
        }

        var compression = ReadUInt16BE(record0, 0);
        var textLength = ReadUInt32BE(record0, 4);
        var textRecordCount = ReadUInt16BE(record0, 8);
        var recordSize = ReadUInt16BE(record0, 10);
        var encryptionType = ReadUInt16BE(record0, 12);
        if (encryptionType != 0)
        {
            throw new NotSupportedException(
                $"The MOBI file '{path}' is DRM-encrypted (encryption type {encryptionType}) and cannot be opened.");
        }

        if (record0.Length < 20 || Encoding.ASCII.GetString(record0, 16, 4) != "MOBI")
        {
            throw new IOException($"The MOBI file '{path}' has no MOBI header in record 0.");
        }

        var mobiHeaderLength = (int)ReadUInt32BE(record0, 20);
        // var mobiType = ReadUInt32BE(record0, 24);
        var encodingValue = ReadUInt32BE(record0, 28);
        var encoding = EncodingFor(encodingValue);

        // EXTH header follows the MOBI header in record 0.
        var exth = ReadExth(record0, 16 + mobiHeaderLength);

        var title = exth.TryGetValue(ExthTitle, out var exthTitle)
            ? encoding.GetString(exthTitle).Trim()
            : "";
        if (title.Length == 0)
        {
            title = name.Length > 0 ? name : Path.GetFileNameWithoutExtension(path);
        }

        var authors = new List<string>();
        if (exth.TryGetValue(ExthAuthor, out var exthAuthor))
        {
            authors = SplitAuthors(encoding.GetString(exthAuthor));
        }

        // ---- Text records ---------------------------------------------------
        if (compression != CompressionNone && compression != CompressionPalmDoc
            && compression != CompressionHuffdic)
        {
            throw new NotSupportedException(
                $"MOBI compression type {compression} is not supported; only uncompressed (1), PalmDoc (2) and Huffdic (17480) are supported.");
        }

        // Huffdic needs the HUFF + CDIC records the MOBI header points at.
        // They are parsed once, then reused for every text record.
        HuffdicDecoder? huffdic = null;
        if (compression == CompressionHuffdic)
        {
            huffdic = HuffdicDecoder.FromRecords(Record, record0, numRecords, path);
        }

        textRecordCount = (ushort)Math.Min(textRecordCount, numRecords - 1);
        var html = new MemoryStream();
        for (var i = 1; i <= textRecordCount; i++)
        {
            var record = Record(i);
            var decompressed = compression == CompressionPalmDoc
                ? DecompressPalmDoc(record)
                : compression == CompressionHuffdic
                    ? huffdic!.Decompress(record, ExpectedTextLength(i, textLength, recordSize))
                    : record;
            html.Write(decompressed, 0, decompressed.Length);
        }

        var htmlText = encoding.GetString(html.ToArray());
        if (!htmlText.Contains("<html", StringComparison.OrdinalIgnoreCase))
        {
            htmlText = "<!DOCTYPE html>\n<html><head><meta charset=\"utf-8\"></head>\n<body>\n"
                + htmlText + "\n</body></html>\n";
        }

        var contentFolder = BookLoader.TempFolderFor(path);
        if (Directory.Exists(contentFolder))
        {
            Directory.Delete(contentFolder, recursive: true);
        }

        Directory.CreateDirectory(contentFolder);
        File.WriteAllText(
            Path.Combine(contentFolder, "index.html"), htmlText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var book = new Book
        {
            Title = title,
            Authors = authors,
            Format = "MOBI",
            SourcePath = path,
            ContentFolder = contentFolder,
            StartHref = "index.html",
            Chapters = new List<Chapter>
            {
                new() { Id = "1", Title = title, FileName = "index.html" },
            },
            TableOfContents = HeadingsAsToc(htmlText),
        };

        // ---- Cover ----------------------------------------------------------
        // EXTH 201 (or 203) holds the index of the record containing the
        // cover image.
        if ((exth.TryGetValue(ExthCoverOffset, out var coverRecordBytes)
                || exth.TryGetValue(ExthCoverOffsetThumbnail, out coverRecordBytes))
            && coverRecordBytes.Length >= 4)
        {
            var coverRecordIndex = (int)ReadUInt32BE(coverRecordBytes, 0);
            if (coverRecordIndex > 0 && coverRecordIndex < numRecords)
            {
                var image = Record(coverRecordIndex);
                var extension = DetectImageExtension(image);
                if (extension is not null && image.Length > 0)
                {
                    Directory.CreateDirectory(AppData.CoversFolder);
                    var storedCover = BookLoader.CoverPathFor(path, extension);
                    File.WriteAllBytes(storedCover, image);
                    book.CoverPath = storedCover;
                    book.CoverImage = image;
                }
            }
        }

        return book;
    }

    // ---- EXTH ---------------------------------------------------------------

    /// <summary>
    /// Reads the EXTH header at <paramref name="offset"/> in record 0 into a
    /// map of record type to raw data bytes. Returns an empty map when there
    /// is no EXTH header.
    /// </summary>
    private static Dictionary<uint, byte[]> ReadExth(byte[] record0, int offset)
    {
        var result = new Dictionary<uint, byte[]>();
        if (offset < 0 || offset + 12 > record0.Length
            || Encoding.ASCII.GetString(record0, offset, 4) != "EXTH")
        {
            return result;
        }

        var headerLength = (int)ReadUInt32BE(record0, offset + 4);
        var recordCount = ReadUInt32BE(record0, offset + 8);
        var at = offset + 12;
        var end = Math.Min(record0.Length, offset + headerLength);
        for (var i = 0; i < recordCount && at + 8 <= end; i++)
        {
            var type = ReadUInt32BE(record0, at);
            var length = (int)ReadUInt32BE(record0, at + 4);
            if (length < 8 || at + length > end)
            {
                break;
            }

            result[type] = record0[(at + 8)..(at + length)];
            at += length;
        }

        return result;
    }

    // ---- PalmDoc LZ77 -------------------------------------------------------
    //
    // The published PalmDoc algorithm (one byte at a time):
    //   0x00            literal byte 0
    //   0x01-0x08       a run of literals: copy the next n bytes as they are
    //                   (this is how bytes 0x01-0x08 and 0x80-0xFF are stored)
    //   0x09-0x7F       literal byte
    //   0x80-0xBF       back-reference: this byte and the next form a 16-bit
    //                   big-endian value V; distance = (V >> 3) & 0x7FF
    //                   (1..2047 back from the end of the output) and
    //                   length = (V & 0x07) + 3 (3..10 bytes). Copy byte by
    //                   byte so overlapping matches repeat correctly.
    //   0xC0-0xFF       a space, then the byte XOR 0x80
    //
    // NOTE: the task brief's draft of the back-reference formula
    // (length = ((c >> 5) & 0x07) + 3, distance = ((c & 0x1F) << 8) + next + 1)
    // is wrong — checked against the published spec and its worked example
    // (bytes 80 43 mean distance 8, length 6), it gives length 7 / distance
    // 68. The formula below is the published one.

    /// <summary>Decompresses one PalmDoc-LZ77 compressed record.</summary>
    internal static byte[] DecompressPalmDoc(byte[] data)
    {
        // A List<byte> is used (rather than a MemoryStream) so back-reference
        // copies can read bytes written a moment earlier, including when the
        // match overlaps its own output.
        var output = new List<byte>(data.Length * 2);
        var i = 0;
        while (i < data.Length)
        {
            var c = data[i++];
            if (c == 0x00 || (c >= 0x09 && c <= 0x7F))
            {
                output.Add(c);
            }
            else if (c >= 0x01 && c <= 0x08)
            {
                // Literal run: copy the next c bytes as they are.
                var count = Math.Min(c, data.Length - i);
                for (var n = 0; n < count; n++)
                {
                    output.Add(data[i + n]);
                }

                i += count;
            }
            else if (c >= 0x80 && c <= 0xBF)
            {
                if (i >= data.Length)
                {
                    break; // truncated back-reference; stop, don't crash
                }

                var next = data[i++];
                var value = (c << 8) | next;
                var distance = (value >> 3) & 0x7FF;
                var length = (value & 0x07) + 3;
                if (distance == 0 || distance > output.Count)
                {
                    break; // corrupt back-reference; stop, don't crash
                }

                // Copy byte by byte: the source may overlap the destination.
                var start = output.Count - distance;
                for (var n = 0; n < length; n++)
                {
                    output.Add(output[start + n]);
                }
            }
            else // 0xC0-0xFF: a space, then (c XOR 0x80)
            {
                output.Add(0x20);
                output.Add((byte)(c ^ 0x80));
            }
        }

        return output.ToArray();
    }

    // ---- Huffdic (Huffman) --------------------------------------------------
    //
    // Compression type 17480. The text records are Huffman-coded against a
    // phrase dictionary. The tables live in the records the MOBI header
    // points at (Huffman record offset / count, MOBI-header offsets 96/100,
    // i.e. record-0 offsets 112/116): one HUFF record, then one or more
    // CDIC records. All integers are big-endian; bits are read most
    // significant first. (Public format description; see the README.)
    //
    // HUFF record:
    //   0  "HUFF", 4 headerLength (24), 8 cacheOffset (first table, 256
    //   UInt32, usually 24), 12 baseOffset (second table, 64 UInt32,
    //   usually 1048), 16 eight bytes unknown.
    //   First (cache) table, indexed by the next 8 bits of input; each
    //   32-bit entry holds, most-significant-bit first: bits 0-4 the code
    //   length (1-32), bit 7 a flag that the code is complete within those
    //   8 bits, bits 8-31 a "maxcode" value. (In the LSB-first numbering
    //   some references use, that is bits 27-31 length, bit 24 flag,
    //   bits 0-23 maxcode.)
    //   Second (base) table: 32 pairs, one per code length 1-32: the
    //   smallest code of that length, then the largest.
    // CDIC record:
    //   0 "CDIC", 4 headerLength (16), 8 phraseCount (total phrases in all
    //   CDIC records), 12 bits (each CDIC record holds at most 2^bits
    //   phrases), 16 UInt16 offsets, one per phrase in this record,
    //   counted from byte 16. At each offset is a phrase: a UInt16 whose
    //   bits 0-14 are its length and bit 15 is a flag, then the bytes.
    //   Flag set: plain text. Flag clear: the bytes are themselves
    //   Huffman-coded and must be decoded the same way first.
    //   The phrases of all CDIC records are numbered in one sequence.
    //
    // Decoding one symbol:
    //   1. Look at the next 32 bits as an unsigned number, "code".
    //   2. Look up the top 8 bits in the cache table for a length, the
    //      flag and a maxcode. If the flag is clear, increase the length
    //      while "code" is less than the base table's smallest code for
    //      that length, then take the maxcode from the base table.
    //   3. The phrase number is (maxcode - code) >> (32 - length).
    //      The maxcode is stored so that this is the phrase's index in
    //      the CDIC sequence; in plain arithmetic it is the stored
    //      maxcode value minus the code's value in its top "length" bits
    //      (the published left-aligned form needs wider-than-32-bit
    //      arithmetic, because the stored value can exceed the code
    //      length's range — the two forms are equal).
    //   4. Stop when fewer bits are left than the next code needs; the
    //      end of a record is padding.

    /// <summary>
    /// Huffman (Huffdic) decoder for MOBI text records, built from the
    /// HUFF + CDIC records the MOBI header points at.
    /// </summary>
    private sealed class HuffdicDecoder
    {
        private readonly uint[] _cache = new uint[256];
        private readonly uint[] _baseMin = new uint[33]; // 1-based by length
        private readonly uint[] _baseMax = new uint[33]; // 1-based by length
        private readonly List<(byte[] Data, bool IsPlain)> _phrases = new();
        private readonly List<byte[]?> _resolved = new();

        private HuffdicDecoder()
        {
        }

        /// <summary>
        /// Builds a decoder from the HUFF + CDIC records. <paramref name="record"/>
        /// fetches a record by index (the PalmDB record list).
        /// </summary>
        public static HuffdicDecoder FromRecords(
            Func<int, byte[]> record, byte[] record0, int numRecords, string path)
        {
            // MOBI header offsets 96/100 (Huffman record offset/count),
            // record-0 offsets 112/116 (16-byte PalmDoc header prefix).
            if (record0.Length < 120)
            {
                throw new NotSupportedException(
                    "Huffdic-compressed MOBI is not supported: the MOBI header is too short to hold the Huffman table location.");
            }

            var huffOffset = (int)ReadUInt32BE(record0, 112);
            var huffCount = (int)ReadUInt32BE(record0, 116);
            if (huffOffset <= 0 || huffCount < 1
                || huffOffset >= numRecords || huffOffset + huffCount > numRecords)
            {
                throw new NotSupportedException(
                    "Huffdic-compressed MOBI is not supported: the Huffman table records are missing or out of range.");
            }

            var decoder = new HuffdicDecoder();

            // ---- HUFF record ------------------------------------------------
            var huff = record(huffOffset);
            if (huff.Length < 24 || Encoding.ASCII.GetString(huff, 0, 4) != "HUFF")
            {
                throw new NotSupportedException(
                    "Huffdic-compressed MOBI is not supported: the HUFF record is missing or malformed.");
            }

            var cacheOffset = (int)ReadUInt32BE(huff, 8);
            var baseOffset = (int)ReadUInt32BE(huff, 12);
            if (cacheOffset < 0 || cacheOffset + (256 * 4) > huff.Length
                || baseOffset < 0 || baseOffset + (64 * 4) > huff.Length)
            {
                throw new NotSupportedException(
                    "Huffdic-compressed MOBI is not supported: the HUFF record's tables are out of range.");
            }

            for (var i = 0; i < 256; i++)
            {
                decoder._cache[i] = ReadUInt32BE(huff, cacheOffset + (i * 4));
            }

            for (var len = 1; len <= 32; len++)
            {
                decoder._baseMin[len] = ReadUInt32BE(huff, baseOffset + ((len - 1) * 2 * 4));
                decoder._baseMax[len] = ReadUInt32BE(huff, baseOffset + (((len - 1) * 2 + 1) * 4));
            }

            // ---- CDIC records: the phrase dictionary ------------------------
            var totalPhrases = -1;
            var phrasesRead = 0;
            for (var r = 1; r < huffCount; r++)
            {
                var cdic = record(huffOffset + r);
                if (cdic.Length < 16 || Encoding.ASCII.GetString(cdic, 0, 4) != "CDIC")
                {
                    throw new NotSupportedException(
                        "Huffdic-compressed MOBI is not supported: a CDIC record is missing or malformed.");
                }

                var phraseCount = (int)ReadUInt32BE(cdic, 8);
                var bits = (int)ReadUInt32BE(cdic, 12);
                if (totalPhrases < 0)
                {
                    totalPhrases = phraseCount;
                }

                if (bits < 0 || bits > 16)
                {
                    throw new NotSupportedException(
                        "Huffdic-compressed MOBI is not supported: a CDIC record has an invalid phrase limit.");
                }

                var maxInRecord = 1 << bits;
                var inRecord = Math.Min(maxInRecord, totalPhrases - phrasesRead);
                if (inRecord <= 0)
                {
                    break;
                }

                if (16 + (inRecord * 2) > cdic.Length)
                {
                    throw new NotSupportedException(
                        "Huffdic-compressed MOBI is not supported: a CDIC record is truncated.");
                }

                for (var i = 0; i < inRecord; i++)
                {
                    var at = 16 + ReadUInt16BE(cdic, 16 + (i * 2));
                    if (at < 0 || at + 2 > cdic.Length)
                    {
                        throw new NotSupportedException(
                            "Huffdic-compressed MOBI is not supported: a CDIC phrase offset is out of range.");
                    }

                    var header = ReadUInt16BE(cdic, at);
                    var length = header & 0x7FFF;
                    var isPlain = (header & 0x8000) != 0;
                    if (at + 2 + length > cdic.Length)
                    {
                        throw new NotSupportedException(
                            "Huffdic-compressed MOBI is not supported: a CDIC phrase is truncated.");
                    }

                    decoder._phrases.Add((cdic[(at + 2)..(at + 2 + length)], isPlain));
                    decoder._resolved.Add(null);
                    phrasesRead++;
                }
            }

            if (totalPhrases < 0 || phrasesRead < totalPhrases || decoder._phrases.Count == 0)
            {
                throw new NotSupportedException(
                    "Huffdic-compressed MOBI is not supported: the phrase dictionary is incomplete.");
            }

            return decoder;
        }

        /// <summary>
        /// Decompresses one Huffdic-compressed text record.
        /// <paramref name="maxOutputBytes"/> is the record's expected
        /// decompressed length (from the PalmDoc header: each record holds
        /// up to <c>recordSize</c> bytes, the last one the remainder of
        /// <c>textLength</c>). Huffdic is bit-oriented, so the padding
        /// zeros at the end of a record could otherwise decode as extra
        /// phrases; decoding stops once the expected length is reached.
        /// A value of 0 or less means "no limit" (unknown length).
        /// </summary>
        public byte[] Decompress(byte[] data, int maxOutputBytes)
        {
            var output = new List<byte>(data.Length * 2);
            var reader = new BitReader(data);
            while (reader.BitsRemaining > 0)
            {
                uint code = reader.Peek32();
                var top8 = (int)(code >> 24);
                uint entry = _cache[top8];
                var length = (int)((entry >> 27) & 0x1F);
                var flag = (int)((entry >> 24) & 0x01);
                uint maxcodeValue = entry & 0xFFFFFF;
                if (length <= 0 || length > 32)
                {
                    break; // corrupt table entry; stop rather than crash
                }

                if (flag == 0)
                {
                    // Longer code: refine the length against the base
                    // table, then take the maxcode from it.
                    while (length < 32 && code < MinCode(length))
                    {
                        length++;
                    }

                    if (length <= 0 || length > 32)
                    {
                        break;
                    }

                    maxcodeValue = _baseMax[length];
                }

                // The code's value in its top "length" bits, and the
                // phrase index: the stored maxcode minus that value.
                uint codeValue = code >> (32 - length);
                if (codeValue > maxcodeValue)
                {
                    break; // corrupt code; stop rather than crash
                }

                var phraseIndex = (int)(maxcodeValue - codeValue);
                if (phraseIndex < 0 || phraseIndex >= _phrases.Count)
                {
                    break; // corrupt code; stop rather than crash
                }

                output.AddRange(ResolvePhrase(phraseIndex, depth: 0));
                reader.SkipBits(length);
                if (maxOutputBytes > 0 && output.Count >= maxOutputBytes)
                {
                    break;
                }
            }

            if (maxOutputBytes > 0 && output.Count > maxOutputBytes)
            {
                output.RemoveRange(maxOutputBytes, output.Count - maxOutputBytes);
            }

            return output.ToArray();
        }

        /// <summary>
        /// The smallest code of the given length, left-aligned to 32 bits
        /// (for the length-refinement comparison).
        /// </summary>
        private uint MinCode(int length) => _baseMin[length] << (32 - length);

        /// <summary>
        /// Resolves a phrase index to its bytes. A phrase whose flag is
        /// clear is itself Huffman-coded: decode it the same way and join
        /// the sub-phrases. Results are memoised; depth is capped so a
        /// corrupt dictionary cannot recurse forever.
        /// </summary>
        private byte[] ResolvePhrase(int index, int depth)
        {
            if (_resolved[index] is { } cached)
            {
                return cached;
            }

            var (data, isPlain) = _phrases[index];
            byte[] result;
            if (isPlain || depth >= 8)
            {
                result = data;
            }
            else
            {
                // Decode the phrase's own bytes as a Huffman stream and
                // join the phrases it names.
                var joined = new List<byte>();
                var reader = new BitReader(data);
                var guard = 0;
                while (reader.BitsRemaining > 0 && guard++ < 4096)
                {
                    uint code = reader.Peek32();
                    var top8 = (int)(code >> 24);
                    uint entry = _cache[top8];
                    var length = (int)((entry >> 27) & 0x1F);
                    var flag = (int)((entry >> 24) & 0x01);
                    uint maxcodeValue = entry & 0xFFFFFF;
                    if (length <= 0 || length > 32)
                    {
                        break;
                    }

                    if (flag == 0)
                    {
                        while (length < 32 && code < MinCode(length))
                        {
                            length++;
                        }

                        if (length <= 0 || length > 32)
                        {
                            break;
                        }

                        maxcodeValue = _baseMax[length];
                    }

                    uint codeValue = code >> (32 - length);
                    if (codeValue > maxcodeValue)
                    {
                        break;
                    }

                    var sub = (int)(maxcodeValue - codeValue);
                    if (sub < 0 || sub >= _phrases.Count)
                    {
                        break;
                    }

                    joined.AddRange(ResolvePhrase(sub, depth + 1));
                    reader.SkipBits(length);
                }

                result = joined.ToArray();
            }

            _resolved[index] = result;
            return result;
        }

        /// <summary>
        /// Reads a byte array as a bit stream, most significant bit first.
        /// </summary>
        private sealed class BitReader
        {
            private readonly byte[] _data;
            private int _bitPos;

            public BitReader(byte[] data)
            {
                _data = data;
            }

            public int BitsRemaining => (_data.Length * 8) - _bitPos;

            /// <summary>
            /// The next 32 bits as an unsigned number, the next bit in the
            /// most significant position; zero-padded at the end of the
            /// stream (the end of a record is padding).
            /// </summary>
            public uint Peek32()
            {
                uint value = 0;
                var bits = Math.Min(32, BitsRemaining);
                for (var i = 0; i < bits; i++)
                {
                    var bitIndex = _bitPos + i;
                    var bit = (_data[bitIndex / 8] >> (7 - (bitIndex % 8))) & 1;
                    value = (value << 1) | (uint)bit;
                }

                return value << (32 - bits);
            }

            public void SkipBits(int count)
            {
                _bitPos = Math.Min(_data.Length * 8, _bitPos + count);
            }
        }
    }

    // ---- Helpers --------------------------------------------------------------

    /// <summary>
    /// The expected decompressed length of text record <paramref name="index"/>
    /// (1-based): up to <paramref name="recordSize"/> bytes, the last record
    /// holding the remainder of <paramref name="textLength"/>. Returns 0
    /// when the header does not give a usable length (no limit applied).
    /// </summary>
    private static int ExpectedTextLength(int index, uint textLength, ushort recordSize)
    {
        if (textLength == 0 || recordSize == 0)
        {
            return 0;
        }

        long remaining = (long)textLength - ((long)(index - 1) * recordSize);
        if (remaining <= 0)
        {
            return 0;
        }

        return (int)Math.Min(recordSize, remaining);
    }

    private static Encoding EncodingFor(uint value) => value switch
    {
        65001 => Encoding.UTF8,
        1252 => Encoding.GetEncoding(1252),
        _ => Encoding.GetEncoding(1252), // cp1252 is the MOBI default
    };

    private static List<string> SplitAuthors(string value)
    {
        return value
            .Split(new[] { "; ", ", " }, StringSplitOptions.RemoveEmptyEntries)
            .Select(a => a.Trim().TrimEnd(';', ','))
            .Where(a => a.Length > 0)
            .ToList();
    }

    /// <summary>Detects JPEG / PNG / GIF from the magic bytes; null when unknown.</summary>
    private static string? DetectImageExtension(byte[] image)
    {
        if (image.Length >= 3 && image[0] == 0xFF && image[1] == 0xD8 && image[2] == 0xFF)
        {
            return ".jpg";
        }

        if (image.Length >= 4 && image[0] == 0x89 && image[1] == 0x50 && image[2] == 0x4E && image[3] == 0x47)
        {
            return ".png";
        }

        if (image.Length >= 3 && image[0] == 0x47 && image[1] == 0x49 && image[2] == 0x46)
        {
            return ".gif";
        }

        return null;
    }

    /// <summary>
    /// Optional TOC: the first-level headings (&lt;h1&gt;/&lt;h2&gt;) in the
    /// book's HTML, each pointing at the single index.html page.
    /// </summary>
    private static List<TocEntry> HeadingsAsToc(string html)
    {
        var entries = new List<TocEntry>();
        foreach (Match match in Regex.Matches(
            html, @"<h[12][^>]*>(.*?)</h[12]>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            var title = Regex.Replace(match.Groups[1].Value, "<[^>]+>", "").Trim();
            if (title.Length > 0)
            {
                entries.Add(new TocEntry { Title = title, Href = "index.html", Level = 0 });
            }
        }

        return entries;
    }

    private static ushort ReadUInt16BE(byte[] data, int offset)
    {
        return (ushort)((data[offset] << 8) | data[offset + 1]);
    }

    private static uint ReadUInt32BE(byte[] data, int offset)
    {
        return ((uint)data[offset] << 24)
            | ((uint)data[offset + 1] << 16)
            | ((uint)data[offset + 2] << 8)
            | data[offset + 3];
    }
}
