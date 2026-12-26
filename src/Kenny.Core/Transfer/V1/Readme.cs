namespace Kenny.Core.Transfer.V1;

/// <summary>What someone without Kenny needs to know, placed in every archive.</summary>
internal static class Readme
{
    public const string Text = """
        KENNY EXPORT
        ============

        This ZIP file holds a complete Kenny document archive: every document of every
        account, including private ones. IT IS NOT ENCRYPTED. Keep it somewhere safe.

        To restore it, install Kenny, sign in as an administrator, open
        Settings > Export & import and choose this file. Do not unpack or change it first.

        WITHOUT KENNY
        -------------

        files/originals/     the original documents, exactly as they were filed.
                             Each file is named after its own SHA-256 checksum.
        files/derivatives/   searchable PDFs and page previews made from the originals
        files/jobs/          pages, recognized text and drafts of each scan or upload
        data/*.ndjson        everything Kenny knows about them: UTF-8 text with one
                             JSON object per line
        manifest.json        what this archive contains and which Kenny made it
        checksums.sha256     the checksum of every other file

        data/documents.ndjson has one line per document. "title", "documentDate" and
        "summary" describe it, and "assets" gives the path of its files; the asset with
        the kind "Original" is the document itself. "correspondentId", "typeId" and
        "tagIds" are the "id" values in correspondents, document-types and tags.
        data/page-texts.ndjson has the recognized text of each page.

        To check that nothing was damaged, unpack the file and run in its folder:

            sha256sum --check --quiet checksums.sha256

        The checksums find damage. They do not prove who made the archive.

        The full description of the format is in Kenny's repository: docs/portable-archive.md

        """;
}
