# Plan: Plans page: drop Refresh, add toggle switch

Repository: `D:\dev\CodeAssistant`

## TL;DR

In the web app's Plans tab, remove the Refresh button from the sidebar toolbar and replace the 'Show finished plans (n)' checkbox with a toggle switch styled only for this page. The list keeps updating when the tab is opened or the connection comes back, using the existing effect and refresh() logic. The switch is a native checkbox with role="switch", styled in index.css as a track and knob, so keyboard and screen-reader support and the onChange contract are kept. The tests that clicked Refresh switch the tab away and back instead. The README wording is updated.

## Findings

- PlansView.tsx renders .plans-toolbar with a Refresh button (onClick=refresh, disabled when !connected || loading). When finishedCount > 0 it also renders <label className="plans-show-finished"><input type="checkbox" .../> Show finished plans (n)</label>.
- The list loads in useEffect([connected, active]) whenever connected && active. App.tsx keeps the view mounted and passes active={pathname === '/plans'}, so the list reloads on every tab activation and on reconnect without the button. refresh() also re-opens or clears the selected plan and must stay.
- No toggle or switch component or style exists. The global CSS gives input a panel background, border, padding and font, and sets label to display:flex with flex-direction:column. .plans-show-finished only overrides display, so the row layout must be set explicitly.
- CSS variables available: --bg, --panel, --border, --text, --muted, --accent.
- tests/plans.test.mjs: two tests click the 'Refresh' button (lines 139-156 and 158-189). The finished-plans tests (lines 347-400) find the label by its 'Show finished plans' text and the input by type checkbox, and call onChange({ target: { checked } }).
- tests/harness.mjs re-runs useEffect when a dependency changes, so rendering with active:false and then active:true triggers a new ListPlans.
- README.md line 15 describes the 'Show finished plans' checkbox, which 'starts unchecked on each page load'.

## Acceptance criteria

### AC-01

Given the Plans tab, when it is displayed, then there is no Refresh button. When the user leaves the tab and opens it again, the plans list is reloaded and a selected plan that no longer exists is cleared.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-01.1 | Unit | The plans list test asserts that no 'Refresh' button exists. The reworked 'clears the selection' test reopens the tab (active false then true) with an empty list. | cd CodeAssistant.WebApp/ClientApp; node --test tests/plans.test.mjs | Tests pass: no Refresh button, ListPlans is invoked again on reactivation, and the detail shows 'Select a plan.'. |
| AT-01.2 | Unit | The 'a plan opened while the list refreshes stays selected' test triggers the reload by reactivating the tab. | cd CodeAssistant.WebApp/ClientApp; node --test tests/plans.test.mjs | Test passes: 'Cost reporting' stays selected and its markdown 'B' is shown. |

### AC-02

Given at least one finished plan, when the Plans tab loads, then a toggle switch labelled 'Show finished plans (n)' is shown in the off position. Switching it on shows finished plans, and switching it off hides them again.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-02.1 | Unit | The hide-finished test checks that the input has role 'switch', is unchecked with the label count (2), and that onChange true shows the finished plans and their repositories. | cd CodeAssistant.WebApp/ClientApp; node --test tests/plans.test.mjs | Test passes. |
| AT-02.2 | Manual | Run the WebApp, open the Plans tab with finished plans present, click the switch and toggle it with the keyboard (Tab, then Space). | dotnet run --project CodeAssistant.WebApp, then open http://localhost:5173/plans in a browser | A rounded track with a sliding knob, grey when off and accent blue when on, shows a focus outline when reached with the keyboard. Finished plans appear and disappear, and no checkbox square is visible. |

### AC-03

Given no finished plans, then neither the switch nor an empty toolbar is shown. Given a selected finished plan, when the switch is turned off, then its details stay displayed.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-03.1 | Unit | Existing tests for 'no switch without finished plans', with the added check for no .plans-toolbar, and 'keeps the details of a selected finished plan'. | cd CodeAssistant.WebApp/ClientApp; node --test tests/plans.test.mjs | Tests pass. |

### AC-04

Given the change, then the README describes the finished-plans filter as a switch, the full front-end test suite passes, and the production build succeeds.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-04.1 | Integration | Run the full front-end tests and the build, and read the README Web app section. | cd CodeAssistant.WebApp/ClientApp; npm test; npm run build | All tests pass, the tsc + vite build succeeds, and README line 15 mentions the 'Show finished plans' switch instead of a checkbox. |

## Relevant files

- `CodeAssistant.WebApp/ClientApp/src/views/PlansView.tsx` (modify) — Remove the Refresh button and render the toggle switch.
- `CodeAssistant.WebApp/ClientApp/src/index.css` (modify) — Toggle switch styles and toolbar cleanup.
- `CodeAssistant.WebApp/ClientApp/tests/plans.test.mjs` (modify) — Replace the Refresh clicks with tab reactivation and assert the switch.
- `CodeAssistant.WebApp/ClientApp/tests/harness.mjs` (reference) — Hook harness whose useEffect re-runs on dependency change.
- `CodeAssistant.WebApp/ClientApp/src/App.tsx` (reference) — Passes the active prop that triggers reloads.
- `README.md` (modify) — Describe the switch instead of the checkbox.

## Decisions

- The plans list updates only when the Plans tab is opened or the connection comes back; there is no auto-refresh on window focus or timer (user choice).
- The toggle switch is built only for the Plans page, with no shared component (user choice).
- The switch stays a native <input type="checkbox" role="switch"> inside the label, keeping accessibility, the onChange handler and the existing tests' lookup.
- The label text 'Show finished plans (n)', the off default on page load, the state kept across tab switches, and hiding the switch when no plan is finished stay unchanged.
- The .plans-toolbar renders only when there is a finished plan, so the sidebar has no empty toolbar. The unused '.plans-toolbar button' CSS rule is removed.
- Historical plan documents in Plans/ are not edited.

## Out of scope

- Auto-refresh of the plans list on window focus, on a timer, or by server push.
- A reusable toggle switch component for other pages.
- Refresh buttons on the Runs and Compare pages.
- Editing historical plan documents under Plans/.

## Further considerations

1. If plans change often while the tab stays open (e.g. a run finishing), a server-pushed 'plans changed' event could refresh the list without a button.
2. If more switches are needed later, the .toggle-switch styles could be promoted to a shared class or component.
