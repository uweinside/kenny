# Definition of done

Apply the checks that fit the change. A link repair needs a working destination and a clean diff,
not a scanner run. For a migration, check the upgrade path and preservation of existing data.

- [ ] The change meets the request or issue criteria. The diff is focused and preserves unrelated work.
- [ ] For code, `dotnet build` finishes without warnings, `dotnet format --verify-no-changes` is clean,
      and the [affected tests](../testing/verification.md) pass. A bug fix has a regression test that
      fails without it. Report skipped checks and missing prerequisites explicitly.
- [ ] Relevant failure, retry and access paths have been checked. Upgrades preserve saved settings,
      including spending limits, scanners and tags. Check the [data boundary](../security/access-and-data.md)
      and the diff for private material, unintended provider calls and secrets.
- [ ] A change that adds, changes or removes persistent user data has been checked for its effect on export completeness,
      restore correctness and [archive compatibility](../portable-archive.md#changing-the-format). Existing archive
      fixtures are unchanged.
- [ ] The [authoritative docs](working-agreements.md#documentation-and-evidence) reflect what changed.
      Check affected links, examples and agent instructions.
- [ ] Review the actual diff, address feedback and record what was verified and what was not.
      Follow the applicable [branch and approval rules](working-agreements.md#git) before publishing.
