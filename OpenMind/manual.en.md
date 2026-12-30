# OpenMind

Double-click empty canvas to create a floating topic. Drag it to move the whole subtree, and press Tab to add a child topic. The context menu supports “Make floating topic” and “Reattach to central topic”.

## Select and edit
- Click to select. Double-click or press F2 to edit the title, and Shift + F2 to edit the note. Press Esc to finish editing, then press it again to clear the selection.
- While editing text, Ctrl + A, cut, copy and text paste apply to the text. If the clipboard holds a screenshot or picture file, Ctrl + V adds or replaces the picture on the current topic without leaving edit mode. Finish IME candidate selection first. Enter inserts a line break in a note.
- Tab or Insert adds a child topic. Enter adds a sibling topic. When the central topic is selected, Enter also adds a child topic.
- Arrow keys switch topics. Home goes to the central topic, and End goes to the last visible topic. Shift + ↑ or ↓ extends the selection, and Shift + click selects a range.
- Alt + ↑ or ↓ reorders siblings. Alt + ← or → promotes or demotes a level. Shift + Tab also promotes one level. Multiple branches under the same parent can be adjusted together.
- Ctrl + F finds titles and notes. Enter or F3 finds the next match. Hold Shift to search backward. Esc exits and restores the previous collapse state.

## Node links
- In a canvas or outline title or note, type or paste `https://example.com`, `<https://example.com>` or `[View docs](https://example.com)`. The last form shows only “View docs”, and long links can wrap.
- Click an underlined link to open it in the default browser. Hover to see the target address. You can also right-click and choose “Open link”. Only HTTP and HTTPS are supported.
- To edit a link, click a non-link area of the node and press F2 (Shift + F2 for notes), or use the edit options in the context menu. Editing shows the source text, and leaving edit mode restores the link preview.

## Multi-select and clipboard
- Drag on empty canvas to box-select. Hold Ctrl to click items one by one or add to a box selection. Ctrl + A selects all visible topics. Esc or Ctrl + Shift + A clears the selection.
- Delete removes the selected branches. The central topic is always kept. Backspace only deletes characters.
- Ctrl + X cuts, Ctrl + C copies, and Ctrl + V pastes. With one topic selected, paste becomes its child. With multiple topics or no selection, paste goes to the central topic. Ctrl + D duplicates at the same level.
- Selecting a parent includes all child topics, including collapsed content. A parent and child selected together are handled once. Ctrl + Z undoes the whole batch. Ctrl + Y or Ctrl + Shift + Z redoes.
- Copying into a map keeps notes, pictures, styles and boundaries. Copying into a text editor produces an indented title list. Ctrl + Shift + C copies the Markdown body of the whole map.
- After selecting a topic, you can paste a screenshot directly, or copy a single PNG, JPEG, WebP, GIF or BMP file in File Explorer and paste it on the canvas or outline as a topic picture. When pasting multi-line text, each non-empty line becomes a topic, and space or Tab indent marks the level. If the clipboard starts with a Markdown heading or list item, it is pasted as branches by heading level and list indent, and list markers are not part of the title.

## Layout and direction
- Next to “Lines” on the toolbar, click “Arrange” and choose expand right, expand left, both sides, expand down, expand up, or both up and down. Layout applies to the whole map; you do not need to select a topic first.
- Both-sides layout places first-level branches alternately in order. Editing child topics or collapsing does not move a first-level branch to the other side. Each subtree avoids others by its actual size. With an odd number of direct children, the middle branch aligns with the parent and uses a straight line. With an even number, the parent aligns with the midpoint of the two middle children. Arrow keys move in screen direction. For example, on a left-expanding map, ← enters a child topic and → returns to the parent.
- Choosing a template clears manual positions and keeps branch content, styles, boundaries and collapse state. Choosing the current template again reflows automatically. Ctrl + Z undoes the whole layout.

## Branches and boundaries
- Ctrl + / collapses or expands the selected branch. You can also click the plus or minus at a fork, or the arrow in the outline.
- Both the canvas and the outline support drag to change structure: drop on the middle of a target topic to make it a child; drop on the edge to insert before or after it. While dragging a branch, a translucent subtree preview follows the pointer. Real nodes stay in place and reflow only when you drop on a valid target. You cannot drop onto a descendant of the dragged node.
- Dropping a normal topic on empty space does not change its position; it reflows after a structure change. The central topic and floating topics can still be moved as a whole on the canvas.
- After selecting, click “Add boundary” or press Ctrl + Shift + B. Right-click any member inside the boundary to remove it. Auto layout leaves room for boundary padding and the comment bar.
- Double-click the top of a boundary to enter a comment. Enter or clicking elsewhere saves, and Esc cancels. The comment belongs to the boundary, not a node note, is saved with the boundary in `.omind`, and can be undone.
- When you delete a topic or undo or redo, affected branches reflow. The canvas keeps the current view when the scroll range allows, and does not jump just to restore the selected topic.

## External references

- Paste an absolute `.omind` path into a blank topic title (quotes from File Explorer “Copy as path” are supported). OpenMind adds a map reference and uses the file name without the extension as the title. One undo restores both the title and the reference. Titles that already have text still paste as ordinary text.

- Right-click a topic and choose “External references…”, or add them in Details in the topic inspector. A topic can reference multiple external targets. The canvas shows only a type icon to the right of the title: click to open, hover to see the name and path. More than three go into “More references”. The full list stays in Details.
- `.omind` opens in an OpenMind tab, Markdown uses read-only preview, and web links open in the default browser. References do not copy content or load the target automatically. If the target file is missing, you can relocate it on the original topic. Removing a reference does not delete the source file.
- Local references in `.omind` are stored as relative paths against the document folder when possible. Moving the document and target together keeps the relative location. Save as recalculates paths for the new folder. Across drives, absolute paths are kept. External files still need to be shared separately.

## Colors and node styles

- The top of inspector Style shows the current look. Pick a shape from thumbnails, a color from swatches, and line style and width from samples. The choice applies immediately and can still be undone.
- “Palette” switches the whole map among Rainbow, Ocean, Forest, Sunset or Mono. In the menu, the rounded square is the central topic and the dots are the main branches. The default Rainbow palette shows the central topic with a dark gray fill and white text, gives each main branch its own color, and keeps original colors when siblings are reordered.
- “Lines” can be curve, straight, elbow or dashed.
- Click or box-select topics, then in Style choose rounded, rectangle, capsule, solid, underline or plain text. After you pick a color manually, switching palettes keeps that color. Click the slash on the color row to restore the central topic to the palette, or other topics to the branch color. Resetting default style keeps emoji, pictures and badges.
- “Emoji” can pick an emoji directly, or press Win + . to enter others. “Badge” can pick priority, status or custom text.
- “Picture” chooses a local PNG, JPEG, WebP, GIF or BMP. Native documents keep the original image. The canvas uses a preview scaled to fit within 600 × 420 pixels. Click “Picture” again to replace or remove it.
- Each topic can have one emoji, one picture and one badge at the same time. After box-selecting, you can change several topics at once.

## Topic inspector
- Select a topic and the inspector on the right slides out. Click empty canvas or clear the selection and it slides back. Toolbar “Format” opens Style directly. Right-click “Topic details” opens Details. Drag the left edge of the inspector to resize it.
- Details follow the selected topic: edit the title, write a note, manage emoji/badge and pictures, view links, and locate the topic or its parent. Read-only preview can show details but cannot change content.
- Style can adjust shape, fill, stroke, text, branch lines and boundaries. Select multiple topics to set them together. With a single selection, you can apply the format to siblings or direct children without copying body text or pictures.

## Markdown view
- Click “Markdown” above the outline. Topics and body show in document style by default, with headings, bold, lists, quotes, tables, code and links. Map pictures also appear.
- Double-click text or click “Edit” to edit a title or body in place and preview as you type. Leaving focus or pressing Ctrl + Enter closes the editor. Changes write back to the same map node without changing branches or the original map. Click “Source” to edit the Markdown structure of the whole map.

## View and save
- Ctrl + B shows or hides the outline. Ctrl + L returns to the central topic.
- Ctrl + mouse wheel zooms. Hold Space and drag empty space to pan, or drag with the middle mouse button.
- Ctrl + N creates, Ctrl + O opens, Ctrl + S saves, and Ctrl + Shift + S saves as.
- Edits write automatically to the real file and do not create a recovery draft. After the first edit, a new map is saved as `.omind` and can be found from “Files → Local documents”. The standalone app stores them in `%LOCALAPPDATA%\OpenMind\Documents` by default, and the portable app uses `Data\Documents` next to the program.
- Reopening the map workspace restores the last open tabs and the current tab. Each file remembers its viewport and zoom. Tabs closed by hand do not reopen automatically, and opening them later still returns to the last view. The open-file dialog returns to the last folder by default.
- Only `.omind` can be edited and autosaved. Opening Markdown, XMind, OPML and similar files is a read-only preview. Click “Convert to .omind” or use “Import” to create a real `.omind`; the original file is unchanged.
- Before commit, OpenMind compares the disk version. If another window or program changed the original file, it is not overwritten. Current edits stay in the window; use Ctrl + Shift + S to save as.
- New and Save as default to “OpenMind (.omind)”. Nodes, notes, styles, layout, manual positions, boundaries, collapse state and pictures all live in the same file. To move to another computer, copy that file and open it with Ctrl + O.
- The same picture used on multiple topics is stored once. After the last reference is removed, the next save removes that picture from the package.
- Ctrl + Shift + S Save as offers only `.omind`. In read-only preview you can also use it to choose a save location for `.omind`.
- You can still export Markdown, XMind, OPML and draw.io. Extended styles are read by OpenMind. Markdown files store styles and pictures in hidden comments. Copying Markdown copies only the body.
