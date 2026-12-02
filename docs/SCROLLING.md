# Nested scrolling behavior

DayBell uses one application-wide WPF scroll-wheel routing behavior. It is registered at the
Window preview-event level so the decision is made before nested controls process the wheel.
It does not replace the templates or scroll settings of individual controls.

## Rules

- The nearest enabled ScrollViewer with a usable vertical range keeps native WPF scrolling.
  This preserves the built-in behavior of overflowing ListBox, TextBox, and ordinary
  ScrollViewer controls.
- A viewer with VerticalScrollBarVisibility=Disabled or no vertical overflow is skipped.
  If an ancestor can scroll, the wheel is routed to that ancestor instead of being swallowed
  by the non-scrollable inner control.
- If a viewer has overflow but is already at the edge in the wheel direction, the current
  wheel gesture is stopped there. It is not handed to the parent.
- The edge lock is released by any actual pointer movement; the pointer does not need to
  leave the inner control. While the pointer remains inside that same boundary viewer and
  the wheel direction is unchanged, subsequent wheel input is routed to the nearest
  scrollable ancestor.
- Moving the pointer outside the boundary viewer or reversing the wheel direction restores
  normal inner-first behavior. Reversing direction therefore lets the user scroll the inner
  viewer back from its edge without moving the pointer.
- ComboBox dropdowns and other Popup content live in a separate WPF popup window/tree and
  are not traversed or modified by the owner Window's scroll chain.

For manually routed ancestor scrolling, the implementation honors the Windows
WheelScrollLines setting, including page scrolling and partial high-resolution wheel deltas.

## Windows manual regression checklist

Run these checks on Windows after building the application:

1. Main schedule/history page: wheel over ordinary cards, empty areas, and long page content;
   the page should scroll normally.
2. Meeting workspace: scroll the outer page; scroll the transcript card independently; scroll
   the notes list and long note text independently.
3. Transcript segments list: because its own vertical scrolling is disabled, wheel over it
   should continue scrolling the transcript card/page rather than freezing.
4. Nested boundary hand-off: scroll a long inner list to its top/bottom. Continue turning the
   wheel without moving the pointer; the parent must remain still. Move the pointer by even a
   small amount while keeping it inside the list, then turn the wheel; the parent should scroll.
5. Reverse direction at an inner boundary without moving the pointer; the inner control should
   immediately scroll back.
6. Notes, AI chat, calendar, settings tabs, and recurrence editor: verify all long lists,
   multiline text fields, and page-level viewers still scroll independently.
7. ComboBox dropdowns: open a long dropdown and verify its own item list still scrolls normally.
8. Verify horizontal scrolling, text selection, keyboard navigation, touchpad gestures, and
   scrollbar thumb dragging are unchanged.

The automated tests cover the boundary lock state machine. They do not replace the Windows
manual interaction checks above.
