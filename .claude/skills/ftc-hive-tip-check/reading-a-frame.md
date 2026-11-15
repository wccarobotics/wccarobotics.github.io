# Reading a hive's final position

You are given frames from just after the end of BIOBUZZ matches, one per match. For each hive (red
and blue), decide whether it's in its **start** position or **flipped**, and write the results as
JSON.

Read only the physical hives. Parts of each frame have been cut away or blacked out on purpose, to
hide the score overlay and any other field sharing the stream. If you can still see a score or tip
count, such as on a screen beside the field, ignore it: this reading exists to check those numbers.
Judge each frame on its own, since cameras and fields differ between matches.

## The frame

The frame has already been chosen, so you don't need to judge whether it's the right moment. Report
a hive as `unclear`, and say why in your evidence, if it's being touched, caught partway between its
two positions, or hidden so much that you can't apply any of the cues below. Being partly covered is
fine if you can still apply one.

## The field

From above, with red's alliance area on the left:

```
         flower          blue garden
       +----|----------------====+
       |    :                    |
 red   |    :                    o flower
 area  |  [RED]   [BLUE]         |  blue
       |            :            |  area
 flower o           :            |
       +==========--|------------+
       red garden   flower
```

- **Each hive** has two cells, one at each end, and rocks between two stable positions, with one
  end up and the other end down. Both hives' axes run parallel.
- **Each hive's flower end** is the end whose axis points at a flower, as in the diagram. You don't
  need to find the flowers or alliance areas: the next section gets the flower ends from the hives'
  colours.

**A hive starts with its flower end down.** So:

- Flower end down: `start`.
- Flower end up: `flipped`.

### Finding each hive's flower end

The hives' colours are enough, so you don't need to see a flower. Imagine standing at one hive and
facing the other: the flower end of the hive you're facing is on your right. In the image:

| Where the hives are | Red's flower end | Blue's flower end |
|---|---|---|
| Red to the left of blue | Far | Near |
| Blue to the left of red | Near | Far |
| Red nearer the camera, blue beyond it | Left | Right |
| Blue nearer the camera, red beyond it | Right | Left |

On a diagonal view, the near end is the one towards the end of the floor bar closer to the camera.
Don't go by a cell's height in the image, since a far cell that's down can appear below a near cell.

## Which end is down

A hive can look like up to four "houses": each cell has a near and a far outline, so the smaller
house inside a larger one is usually the same cell. Cells are clear, and you may see one through
another. A cell seen clearly through another still counts, and a far cell can be mostly hidden behind
the other hive, showing only as edges. A hive may sag a little under a load of balls, but it's still
in one of its two positions.

Use whichever of these fits the view:

- **Camera looking along the axes** (each hive's cells appear stacked, one above the other, near the
  sign on the frame). Don't use cell size: the raised cell looks large whichever end it is. Look at
  whether the **lower** cell is in front of or behind the sign and frame, not at how far down it
  reaches:
  - Lower cell **in front**, drawn over the sign or frame legs: that's the near end, down.
  - Lower cell **behind**, cut off by the sign or frame legs: that's the far end, down.
- **Camera about 45 degrees off the axes.** Same idea, for the part of the sign next to each hive: a
  near cell covering it means that hive's near end is down, and a near cell sitting clear above it
  means its near end is up. Judge each hive separately, since a sign covered by one hive says nothing
  about the other. If a hive's near cell is off to one side of the sign, this cue doesn't apply to
  it: use the floor-bar comparison below. The two cells can look almost side by side at this angle,
  so if you're not sure which view you have, use both this cue and the comparison.
- **Camera to the side of the axes** (the two cells are clearly left and right of each other). A
  camera looking down makes the nearer cell sit lower in the image anyway, so don't simply pick the
  lower cell. Use the floor-bar comparison.

**Floor-bar comparison:** the frame is two A-frames, one under each hive, joined at the top by a beam
that carries the sign and the hives' pivots. A hive's bar is the one along the floor under its pivot,
and it runs parallel to the hive's axis. Draw a line through the centres of the hive's two cells and
compare its slope in the image with the bar's. The end that drops relative to the bar's direction is
down. Skip this when looking along the axes, where the bars run almost straight up the image.

Supporting cues, in any view:

- **Balls resting inside a cell** mean that cell is up, because a downward cell spills. An empty cell
  tells you nothing, and a ball resting on the frame or sign can look as if it's inside a cell.
- **AprilTags** are on each cell's underside. If you can see them, on either of a hive's cells, that
  hive's undersides are tilted towards the camera, so its near end is up. They're often too small to
  make out, and not seeing them tells you nothing.

## Check your reading

The hives start leaning opposite ways. So:

- Same state (both `start` or both `flipped`): they lean **opposite** ways.
- Different states: they lean the **same** way. Looking along the axes, that means both far cells are
  down or both near cells are down, so the two hives look alike.

Judge the lean directly from the image, without using landmarks. If it disagrees with your two
states, one of them is wrong: look again.

## Report it

Write this JSON to the path you were given, with an entry per match. Use `unclear` for a hive when
you can't tell, since a wrong reading costs more than an `unclear` one. The values here only show the
format.

```json
{
  "Q98": {"red": "start", "blue": "flipped"},
  "Q99": {"red": "unclear", "blue": "start"}
}
```

If your brief asks for evidence, add an `evidence` field to each entry: for each hive, where its
flower end is and which cue showed the down end.
