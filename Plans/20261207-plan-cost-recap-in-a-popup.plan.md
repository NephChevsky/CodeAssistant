# Plan: Plan cost recap in a popup

Repository: `D:\dev\CodeAssistant`

## TL;DR

In the web app's Plans tab, the cost breakdown (PlanCosts) is no longer rendered inline in the plan detail. A 'Costs ($x.xxxx)' button in the plan detail toolbar, next to Implement / Resume implementation, opens it in a modal popup titled 'Plan costs'. The button is hidden for plans without cost data. The popup closes with its close button or the Escape key, but not by clicking outside, and it closes automatically when the shown plan changes. The work adds a small reusable Modal component (the first popup in the app, with no new dependency), cost helpers exported from PlanCosts.tsx, CSS in index.css, updated front-end tests and a README update.

## Findings

- The cost recap is rendered only in ClientApp/src/views/PlansView.tsx, as `{shown.plan?.costs && <PlanCosts costs={shown.plan.costs} />}` between the plan markdown and PlanTasks.
- components/PlanCosts.tsx is self-contained and imports only types. It returns null when there is no planning cost and no implementation run, and computes the total as planning.total plus the sum of run totals, matching the server's PlanCosts.Total.
- The `.plans-detail-toolbar` div already holds the Implement / Resume implementation button and is rendered only when `selectedPlan` is found. It has no CSS of its own.
- The app has no modal, dialog or popup yet. Styling is global in src/index.css with dark-theme variables (--bg, --panel, --border, --text, --muted, --accent).
- Front-end tests run with `node --test tests/` (npm test in ClientApp). tests/harness.mjs shallow-renders components with stubbed hooks and a stubbed jsx runtime. Modules in `modules` are stubs, while modules in `componentPaths` are transpiled from src and loaded for real. PlanCosts is currently stubbed.
- tests/plans.test.mjs, test 'plans view shows the total cost in the list and the cost breakdown in the detail' (lines 264–300), asserts that the detail children are ['plans-detail-toolbar','plan-document','PlanCosts','PlanTasks'] and must change.
- README.md line 21 says the Plans tab shows the cost breakdown 'in the detail'.

## Acceptance criteria

### AC-01

Given a plan with cost data, when it is opened in the Plans tab, then the plan detail no longer shows the cost breakdown inline, and the toolbar shows a button labelled 'Costs ($x.xxxx)' with the plan's total to 4 decimals.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-01.1 | Unit | Open a costed plan in PlansView with the test harness and inspect the detail and the toolbar. | cd CodeAssistant.WebApp/ClientApp && node --test tests/plans.test.mjs | The detail children are ['plans-detail-toolbar','plan-document','PlanTasks'], with no PlanCosts outside a popup, and a toolbar button reads 'Costs ($0.5000)'. |
| AT-01.2 | Manual | Open a plan with costs in the browser. | dotnet run --project CodeAssistant.WebApp, open the Plans tab and select a plan that has been planned or implemented with cost tracking. | The cost tables no longer appear between the plan text and the tasks. A 'Costs ($…)' button is shown next to Implement, and its total matches the list total. |

### AC-02

Given a plan without cost data, when it is opened in the Plans tab, then no Costs button is shown.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-02.1 | Unit | Open a plan whose plan has no costs in PlansView with the harness. | cd CodeAssistant.WebApp/ClientApp && node --test tests/plans.test.mjs | No button with text starting 'Costs' and no Modal; PlanTasks is still rendered. |

### AC-03

Given a plan with cost data, when the user clicks the Costs button, then a modal popup titled 'Plan costs' opens over the page and shows the full cost breakdown (total, planning phases, implementation runs). Clicking outside the popup does not close it.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-03.1 | Unit | Click the Costs button in the harness and inspect the tree; check that the Modal backdrop has no click handler. | cd CodeAssistant.WebApp/ClientApp && node --test tests/plans.test.mjs | A Modal with title 'Plan costs' contains PlanCosts with the plan's costs. The backdrop node has no onClick, and the dialog has role 'dialog' and aria-modal 'true'. |
| AT-03.2 | Manual | Click the Costs button in the browser, then click on the dimmed area outside the popup. | dotnet run --project CodeAssistant.WebApp, then Plans tab > costed plan > Costs. | A centred popup with a 'Plan costs' title shows the breakdown and scrolls if it is tall. Clicking outside leaves it open. |

### AC-04

Given the cost popup is open, when the user clicks its close button or presses Escape, then the popup closes.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-04.1 | Unit | Call the Modal's onKeyDown with Escape and with Enter, and click its close button; in PlansView, call the Modal's onClose. | cd CodeAssistant.WebApp/ClientApp && node --test tests/plans.test.mjs | Escape and the close button each call onClose; Enter does not. After onClose, PlansView no longer renders the Modal. |
| AT-04.2 | Manual | Open the popup, press Escape; open it again and click ×. | dotnet run --project CodeAssistant.WebApp, then Plans tab > costed plan > Costs. | The popup closes both times, and focus starts on the close button when the popup opens. |

### AC-05

Given the cost popup is open, when the shown plan changes (another plan is selected, or a refresh reopens or clears the selection), then the popup is closed.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-05.1 | Unit | With the popup open in the harness, open another plan and re-render. | cd CodeAssistant.WebApp/ClientApp && node --test tests/plans.test.mjs | No Modal is rendered after the other plan is opened. |

## Relevant files

- `CodeAssistant.WebApp/ClientApp/src/views/PlansView.tsx` (modify) — Remove the inline cost recap; add the Costs button and the popup state.
- `CodeAssistant.WebApp/ClientApp/src/components/PlanCosts.tsx` (modify) — Export hasPlanCosts / planCostTotal helpers and reuse them.
- `CodeAssistant.WebApp/ClientApp/src/components/Modal.tsx` (create) — Reusable modal popup closing with a close button or Escape.
- `CodeAssistant.WebApp/ClientApp/src/index.css` (modify) — Modal and toolbar styles.
- `CodeAssistant.WebApp/ClientApp/tests/harness.mjs` (modify) — Load the real PlanCosts and Modal modules.
- `CodeAssistant.WebApp/ClientApp/tests/plans.test.mjs` (modify) — Update the plan detail cost test; add Modal and popup tests.
- `README.md` (modify) — Document the Costs button and popup.
- `CodeAssistant.Lib/Models/PlanCosts.cs` (reference) — Server total formula that the client helper mirrors.

## Decisions

- The cost breakdown is no longer inline; a toolbar button opens it in a popup (user request).
- The button label includes the total with 4 decimals, e.g. 'Costs ($1.2346)' (user choice).
- The button is hidden when the plan has no cost data (user choice).
- The popup closes with a close button or the Escape key; clicking the backdrop does not close it (user choice).
- The popup is modal (a backdrop covers the page) and closes automatically when the shown plan changes or disappears (assumption).
- A generic Modal component in components/Modal.tsx, built with plain React and CSS and no library or native <dialog>, keeps it pure and testable with the existing shallow harness. Escape is handled by an onKeyDown on the dialog. Focus starts on the close button (autoFocus), and the dialog has tabIndex=-1 so that clicks inside keep the focus in the popup.
- hasPlanCosts and planCostTotal helpers are exported from PlanCosts.tsx and used by both PlanCosts and PlansView, so the button total and the popup total always match. The harness loads the real PlanCosts.tsx instead of a stub, which still shallow-renders and keeps byComponent('PlanCosts') working.

## Out of scope

- Changes to how costs are computed, stored or listed (the plan list total stays as is).
- The live session cost shown in the Chat, Plan feature and Runs tabs.
- The TUI app and any server or hub changes.
- Adding a UI or modal library.

## Further considerations

1. Focus is not fully trapped inside the popup: Tab can reach page elements behind the backdrop. A focus trap could be added later if needed.
2. The Modal component could be reused later for other popups, for example run details.
