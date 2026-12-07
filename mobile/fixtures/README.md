# Shared test vectors

JSON test vectors generated from the desktop C# logic (`src/TeamsFast.Core`). The Android (Kotlin) and iOS (Swift) ports
load these files and must produce the same results. The files are generated; do not edit them by hand.

## Format

One file per area:

```json
{
  "area": "text-fold",
  "version": 1,
  "cases": [
    { "name": "fold:Dự Án", "input": { "text": "Dự Án" }, "expected": { "folded": "du an" } }
  ]
}
```

- `area` matches the file name (without `.json`); `version` is the format version (bump it on a breaking change).
- Every case has a unique-ish `name`, an `input` object and an `expected` object. Field names are camelCase.
- Optional values are `null` in JSON. Enum values are the C# names (`Group`, `OneOnOne`, `Image`, `ScrollToEnd`, ...).
- Files are UTF-8 without BOM, LF line endings, two-space indentation, deterministic ordering.

## Areas

| File | C# source | Notes |
| --- | --- | --- |
| `sanitizer.json` | `Html/MessageSanitizer`, `MessageDocument` | `input.content`/`contentType` (`html` or `text`) to a block/inline tree plus `plainText`. |
| `url-policy.json` | `Html/UrlPolicy` | `input.function` selects `safeLink`, `imageSource`, `findUrls` or `sanitizeFileName`. |
| `search-snippet.json` | `Html/SearchSnippet` | Runs of text with `bold` style for matched terms. |
| `text-fold.json` | `Models/FolderRules.cs` `TextFold` | Vietnamese-aware diacritic folding. |
| `folder-rules.json` | `FolderRuleResolver` | Title/kind/member rules; first folder in sort order wins. |
| `read-mark-policy.json` | `Ui/ReadMarkPolicy` | Truth table plus the debounce in milliseconds. |
| `bottom-pin-tracker.json` | `Ui/BottomPinTracker` | A list of `steps`; `expected.afterEachStep` has the returned `action` and the state after each step. |
| `reaction-summary.json` | `Models/Reactions.cs` `ReactionSummary` | Chips (grouping, names, tooltip) and unresolved user ids. |
| `file-preview-policy.json` | `Files/FilePreviewPolicy` | `input.function` selects `classify`, `canPreview`, `encodeSharingUrl` or `formatSize`. |

Not exported yet: the HTML tokenizer/tree parser (`HtmlTokenizer.cs`) is `internal`; it is covered through the sanitizer vectors.

## Regenerate

From the repository root:

```
dotnet run --project tools/export-fixtures -- mobile/fixtures
```

Commit the regenerated files together with the change to the desktop logic that caused them.
