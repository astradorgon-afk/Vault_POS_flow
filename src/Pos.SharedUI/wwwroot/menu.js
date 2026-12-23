// Scrolls the menu only as far as it takes to show a section that was just opened.
export function show(section) {
    section?.scrollIntoView({ block: 'nearest' });
}
