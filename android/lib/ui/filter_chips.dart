import 'package:flutter/cupertino.dart';
import 'style.dart';
import 'swipe_pages.dart';

/// Compact horizontal choices, matching the supplied search reference.
/// Colors belong to these controls, never to the surrounding media text.
class FilterChoice {
  const FilterChoice(this.id, this.label);
  final String id, label;
}

class FilterChips extends StatelessWidget {
  const FilterChips({
    super.key,
    required this.name,
    required this.choices,
    required this.selected,
    required this.onSelected,
  });
  final String name, selected;
  final List<FilterChoice> choices;
  final ValueChanged<String> onSelected;
  @override
  Widget build(BuildContext context) => HorizontalPageSwipeBoundary(
    child: SingleChildScrollView(
      scrollDirection: Axis.horizontal,
      padding: EdgeInsets.symmetric(horizontal: contentInset(context)),
      child: Row(
        children: [
          for (final choice in choices)
            Padding(
              padding: const EdgeInsets.only(right: 6, bottom: 3, top: 3),
              child: Semantics(
                selected: choice.id == selected,
                button: true,
                child: CupertinoButton(
                  key: ValueKey('$name-${choice.id}'),
                  minimumSize: const Size(40, 40),
                  padding: EdgeInsets.zero,
                  onPressed: () => onSelected(choice.id),
                  child: LiquidGlassButtonSurface(
                    tone: choice.id == selected
                        ? LiquidGlassButtonTone.selected
                        : LiquidGlassButtonTone.neutral,
                    blur: false,
                    radius: 20,
                    padding: const EdgeInsets.symmetric(
                      horizontal: 13,
                      vertical: 8,
                    ),
                    child: Text(
                      choice.label,
                      style: TextStyle(
                        fontSize: 14,
                        height: 1.25,
                        fontWeight: choice.id == selected
                            ? FontWeight.w700
                            : FontWeight.w500,
                        color: choice.id == selected
                            ? glassSelectedForeground(context)
                            : labelColor(context),
                      ),
                    ),
                  ),
                ),
              ),
            ),
        ],
      ),
    ),
  );
}
