# Meeting AI analysis and text export

The Meeting Workspace displays exactly four server-generated sections:

- **Темы** — topics discussed.
- **Решения** — decisions.
- **Открытые вопросы** — unresolved questions.
- **Предложения задач** — follow-up task proposals.

Items retain the current presentation: title, detail, optional owner and due date, and source transcript segment references. Evidence links continue to navigate to the corresponding full-transcript segment.

The full transcript is a separate meeting artifact. The AI analysis view does not display a shortened transcript or separate short/detailed summaries.

## Export

The **Выгрузить** button is enabled when an analysis result is loaded. It opens the standard Windows Save As dialog, suggests a filename based on the meeting title, and writes the displayed four-section analysis to a TXT file using UTF-8 encoding. Empty sections are omitted, matching the on-screen output. The file is generated locally from the currently displayed analysis; no additional server request is made.
