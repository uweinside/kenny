# Incremental HVE adoption

Kenny is an operational alpha. The aim of adopting Microsoft's Hypervelocity Engineering (HVE)
is to improve work on this existing application, not to initialize a new project or replace its
architecture, tests, delivery pipeline or deployment. This is a direction for experiments, not a
tool installation or a new set of merge requirements.

Try the following steps incrementally on ordinary Kenny issues:

1. **Research:** identify the relevant decision, code path and tests. Separate verified behaviour
   from assumptions.
2. **Plan:** turn the acceptance criteria into a small change and a way to check it. For higher-risk
   work, identify dependencies, data at risk and recovery options before editing.
3. **Implement:** follow the [branch workflow](working-agreements.md#git) and run the
   [affected checks](../testing/verification.md).
4. **Independent review:** try a second reader or a separate agent context against the criteria,
   diff and evidence, rather than relying on the implementer's summary.

For a wording fix, reading the source and checking the link may suffice. A change to archive filing
is a better candidate for all four steps, including review of retry and data-loss cases.
Compare similar changes by time to a verified result, review rework and defects caught before or
after merge. Keep a practice if its benefit justifies the extra effort.

Temporary research, plans and review notes belong in the ignored `.copilot-tracking/` directory
when needed, not in Git. Keep private data out of these notes too. Move only durable, verified
knowledge into its [existing reference](working-agreements.md#documentation-and-evidence).
