# Checklists

The Windows client presents PersonalHub checklists as a dedicated page in the main content area. Selecting a checklist from the catalog navigates to a separate detail page; the detail page has an explicit back action that returns to the catalog.

## Catalog

- Active and archived checklists are separate tabs.
- Search covers checklist titles and item names.
- Checklist title, type and progress use DayBell theme resources so they remain readable in light and dark modes.
- The checklist type selector and tab buttons use the same live theme palette as the rest of the shell.

## Checklist editor

- Items are shown in two visual sections: unchecked first, checked second.
- Both sections preserve one shared global item order (position). Checking an item changes only its visual section; it does not create a separate ordering.
- Checked items use muted text and checkbox colors.
- A thin divider appears only between the checked and unchecked sections.
- Item names are edited directly in the list. Enter saves the current name and inserts a new editable item immediately below it.
- The add-item action creates an inline row; there is no separate item-name input field.
- The drag handle reorders items across both checked and unchecked sections.
- Quantity controls are ordered minus, then plus. Items can also be deleted from the editor.

## Persistence

The UI uses the existing PersonalHub checklist endpoints through PersonalHubClient. Item changes are sent with stable item IDs, checked state, quantity and a normalized global position. PersonalHub remains the source of truth; this UI change does not introduce a local checklist database or a parallel sync path.

## Verification

Validate catalog/detail navigation, editing, Enter-to-insert, drag reordering across sections, checking/unchecking, quantity changes and deletion against a connected PersonalHub account. Verify both themes and a short window height; the shell sidebar must remain vertically scrollable when its contents do not fit.
