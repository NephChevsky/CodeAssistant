# Plan: Plain-language ask_user questions in the planner

Repository: `D:\dev\CodeAssistant`

## TL;DR

Make the planner ask questions that non-technical users understand. Rewrite the ask_user guidance in the planner prompts (Planner.System.md, Planner.Alignment.md) and the planner's ask_user tool and parameter descriptions. The new wording asks for plain language, a short reason why the decision matters, no code identifiers unless essential, one decision per question, and choices that describe their outcome. There are no UI, model or orchestrator changes. A small assertion in PlannerPromptsTests guards the new guidance.

## Findings

- The planner's ask_user is PlannerInteractionTools.AskUserAsync. Its tool description is 'Ask the user a clarifying question and wait for the answer.' and its question parameter description is 'The question, self-contained and concise.'.
- Planner.System.md line 5 and Planner.Alignment.md are the only places that tell the planner how to ask. They mention choices and materiality but nothing about plain language or context.
- The orchestrator has its own ask_user registration in OrchestratorTools with its own description. Implementation.Orchestrator.System.md drives the Skip/Retry/Stop question. Both stay out of scope.
- Prompts are embedded resources extracted to a Prompts/ folder by PromptLibrary. Unedited extracted copies update automatically and user-edited copies are kept.
- PlannerPromptsTests.Render_EmbeddedPlannerTemplates_ResolvesPlaceholdersAndFeedback renders all planner prompts from embedded templates (empty override directory) and asserts their content.
- QuestionCard.tsx renders the question as plain text. It stays unchanged (instructions-only scope).

## Acceptance criteria

### AC-01

Given the embedded planner templates, when the System and Alignment prompts are rendered, then both tell the model to write ask_user questions in plain, non-technical language with a reason why the decision matters and self-explanatory choices, and no placeholder remains unresolved.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-01.1 | Unit | PlannerPromptsTests renders all planner prompts from embedded templates and checks that the System and Alignment prompts contain the plain-language guidance and no '{{'. | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~PlannerPromptsTests" | All PlannerPromptsTests pass. |

### AC-02

Given a planning session, when the planner needs a decision, then its ask_user questions are in plain language, say why they matter, avoid code identifiers, and offer short self-explanatory choices.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-02.1 | Manual | Delete the extracted Prompts/Planner.System.md and Prompts/Planner.Alignment.md (or use a fresh build output) so the new defaults apply. Then start a planning session in the WebApp for a feature with a real design choice and get to the Alignment phase. | Run CodeAssistant.WebApp, open the Plan view, submit a feature request, approve Discovery, and read the questions shown in the question cards. | Each question is understandable without knowing the code. It states what is decided and why, does not rely on class or file names, and the choice buttons describe outcomes. |

### AC-03

Given the change, when the full test suite runs, then all tests pass. Orchestrator ask_user behaviour and implementation prompts are unchanged.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-03.1 | Integration | Run the full xUnit suite after building. | dotnet build CodeAssistant.WebApp.Tests && dotnet test CodeAssistant.WebApp.Tests --no-build | All tests pass, including PromptLibraryTests, which compares the Implementation.* templates exactly. |

## Relevant files

- `CodeAssistant.Lib/Prompts/Planner.System.md` (modify) — Planner system prompt; ask_user guidance bullet.
- `CodeAssistant.Lib/Prompts/Planner.Alignment.md` (modify) — Alignment phase prompt where questions are asked.
- `CodeAssistant.Lib/Tools/PlannerInteractionTools.cs` (modify) — Planner ask_user tool and parameter descriptions seen by the model.
- `CodeAssistant.WebApp.Tests/PlannerPromptsTests.cs` (modify) — Assert the new plain-language guidance is rendered.
- `CodeAssistant.Lib/Tools/OrchestratorTools.cs` (reference) — Orchestrator ask_user, intentionally left unchanged.
- `CodeAssistant.Lib/Prompts/PromptLibrary.cs` (reference) — Prompt extraction/override rules (edited user copies are kept).
- `CodeAssistant.WebApp/ClientApp/src/components/QuestionCard.tsx` (reference) — How questions are displayed (plain text), unchanged.

## Decisions

- Instructions only: change the prompts and the planner ask_user tool descriptions, with no UI, hub model or PlannerQuestion changes.
- Planning only: OrchestratorTools and Implementation.Orchestrator.System.md stay unchanged.
- No new handling for answers that are themselves questions (user: keep as it is).
- No '(recommended)' marking of choices (user: keep as it is).
- No new placeholders, so README.md needs no update.

## Out of scope

- UI changes (context/explanation field, Markdown rendering in QuestionCard).
- Changes to the PlannerQuestion/PendingQuestion models or hub events.
- The orchestrator's ask_user and Implementation.* prompts.
- Special handling of user answers that are themselves questions.
- Marking a recommended choice.

## Further considerations

1. Users who edited their extracted Prompts/Planner.System.md or Planner.Alignment.md keep their version, so they need to merge the new guidance by hand or delete the file to get it.
2. If questions remain hard to follow, a later iteration could add an optional 'context' field shown as Markdown above the question.
3. The same plain-language wording could later be applied to the orchestrator's Skip/Retry/Stop question.
