# Beutl.CefWorker

The process that draws HTML pages with CEF (Chromium Embedded Framework), one page per request, and hands the pixels to
Beutl. It is MIT-licensed. CEF itself is not shipped. A caller has the pinned build installed (`CefComponent`)
before it opens a page, as `HtmlWorkerClient.OpenPageAsync` only starts the worker, and the worker does not start without it
(`HtmlRuntimeMissingException`). Both hosts do that without asking, when a page first needs it (`RuntimeComponentInstaller`, one
download for every page that asks): the headless host has the page wait for it, and the editor, whose preview must go on drawing,
starts it in the background, shows how far it got in the title bar's status, and has only the renders that write their output wait
for it (`IHtmlPageProvider.PrepareForOutputAsync`). `src/Beutl.Html/CefPin.cs` names the version, the downloads and their SHA-1 sums, in one place.

## Why a process of its own

Chromium is large, wants the main thread of its process, and takes a crash with it. The worker runs it off-screen
(windowless, transparent background), speaks the `Beutl.FFmpegIpc` transport and shared memory like the FFmpeg worker does,
and can be killed and started again without the editor noticing more than one failed frame.

## How a frame is drawn

A page follows the HyperFrames contract: `window.__hf.duration` and `window.__hf.seek(t)`. The worker waits until both are
there, and for each frame calls `seek(t)`, waits for what the seek leaves pending (a returned promise, fonts, images, media
that are seeking), asks Chromium for begin frames until the page has run two animation frames, and copies the next paint
into the shared-memory slot of the host. Premultiplied BGRA, sRGB; where the page draws nothing the pixels are transparent.
Lazy loading is off (`blink-settings=lazyLoadEnabled=false`): Chromium would load an `<img loading="lazy">` only near the
viewport, while the seek waits for every image, so one far below it would keep the frame from ever being drawn.
Variables reach the page as `window.__hfVariables`, and through `window.__hyperframes.getVariables()` over the defaults the
page declares in `data-composition-variables`. The bindings in the markup are applied as HyperFrames applies them, while the
page loads, so its scripts find them done: `data-var-text`, `data-var-src` on an image, video, audio or source element, and the
`--id` custom property of each string, number and boolean on the root element, and on a composition whose own `style` sets it.

Chromium runs with `run-all-compositor-stages-before-draw`, so that one begin frame commits, activates and draws what the page
changed; without it the frame that is copied can be the one before (#5958). The copy is asked for with `Invalidate`, which the
capture can drop when it comes soon after another one, so the wait for it starts at 25 ms and doubles up to 250 ms. An answer that
comes after the wait has run out, but before the worker asks again, is taken: asking again would copy two frames for one render into
textures. `BEUTL_CEF_TEST_DROP_REFRESHES=<n>` makes the worker ignore the answers to the first n requests of each render, which
`HtmlRefreshBackoffCefTests` use.

A page reads its variables while it loads, so a frame with other values loads the page again, and a page that takes its length
from a variable has another. The length is read again at the end of every seek, in the script of the seek, and every answer to a
request that seeks the page (a frame, a question about the clips, a measure) carries it as `Duration`: the length for the variables
of that request, where the answer to the open says it for the variables the page was opened with. The host keeps it for each set
of variables, as it keeps frames, and says it again after each call.

### Some clips of a composition

A frame can be asked for some of the top-level timed clips of a composition: the elements that have an `id` and `data-start`, in
the root (the outermost `data-composition-id`, or the body), and that no other timed element or composition holds. A nested
composition is one clip, and what is inside it stays in the page. The request names the clips (`clipIds`) and whether the page
itself is drawn with them (`includePage`); the older `clipId`, one clip, is the same as a request for it alone. After the seek, a
style sheet hides what the request leaves out:

- with the page, only the clips that are not named are hidden, which leaves the page (its background and whatever is outside the
  clips) and the named clips as the browser composes them: a `mix-blend-mode` or a `backdrop-filter` of a clip sees the clips below it;
- without the page, everything that is not a named clip or inside one is hidden, the root and the body with their backgrounds
  included, and each named clip is pinned to the visibility the page gave it, so a page that hides a clip outside its window still does;
- no request for clips draws the page whole.

The style sheet is the worker's: the page's own elements are not touched, the scripts keep running (a hidden clip is still in the
page, and is seeked with it), and the style is taken away for a frame of the whole page.

The engine draws the clips of a composition that sit next to each other on the timeline in one such frame, and splits them where
a Beutl element goes between them or Beutl changes one of them alone. Where it asks for clips in one frame it first asks the page how
it paints them (`QueryHtmlPage`): the worker seeks the page, takes the browser's DOM snapshot with its paint order, and ranks the
clips that paint, from the lowest, with boxes in one stacking context in the order of the document. A clip that the page has and
that paints nothing, such as one that is hidden, is said to have 0, and one that it does not have is left out of the answer. The
engine keeps the clips of a group together only where the timeline agrees with that order, so that a layer the user moved in the
timeline is still in front, and it does not group a clip that the answer leaves out with the clips around it.
A page can stack its clips differently as it plays, so the engine asks for each time that it draws, and keeps the answer for that
time. The question costs the snapshot, which grows with the number of nodes in the page: a fraction of a millisecond more than a
render for a small page, and a few milliseconds for a thousand boxes.
A clip that the engine could not group, or one that Beutl changes alone, is drawn by itself, and what its style reads of what is behind
it is what the next section says.
A frame of some clips is handed over as the frame of the whole page is: as a texture of the GPU where the page has them
(below), and as pixels in the shared memory otherwise.

### A clip that reads what is behind it, where Beutl drew something there

The browser composes the clips of one render, so a `mix-blend-mode` or a `backdrop-filter` of a clip sees the clips below it in the
same render. It cannot see what Beutl drew under the page (an element of the timeline between two clips), so the engine says
what such a clip does to the engine's own picture of it. Where something is drawn below a clip, the question `QueryHtmlPage` carries
`includeStyles`, and each clip's answer also holds what its style does to what is behind it: the computed `mix-blend-mode` and
`backdrop-filter`, the opacity of the clip and of what holds it, its border box and the radii of its corners, whether its element is a
stacking context and a backdrop root, whether its area is not the rectangle of its box in the page's pixels (a rotation, a skew, a scale, 3D, a clip path or a mask),
and whether something inside the clip blends or filters. It is read with the order, at the time of the frame, and costs a read of the
computed style of the clips' subtrees (a fraction of a millisecond per thousand nodes).

What the engine does with it:

| What the clip reads | What the engine does |
| --- | --- |
| `mix-blend-mode` on the clip's element, of the names Beutl has a blend mode for (`multiply`, `screen`, `overlay`, `darken`, `lighten`, `color-dodge`, `color-burn`, `hard-light`, `soft-light`, `difference`, `exclusion`, `hue`, `saturation`, `color`, `luminosity`, `plus-lighter`) | The clip is a part of its own, drawn with that blend mode of Beutl's. A blend mode that the user gave the clip in Beutl is the one that is used |
| `backdrop-filter` of `blur`, `brightness`, `saturate`, `grayscale`, `hue-rotate`, `invert` and `opacity` functions, on a box that is a rectangle with round corners | Beutl filters what is behind the clip with the effects that match, inside the clip's border box and its rounded corners, at the opacity of the element, and the clip's own picture goes over it |
| What has no match: `plus-darker`, `sepia`, `contrast`, `drop-shadow`, `url()`, a filter that does not read, an element that is turned, skewed, scaled (by its transform, its `scale` property, a zoom, or what holds it), in 3D, clipped or masked, corners that are elliptical, or something inside the clip that blends or filters what is outside the clip | The last resort, below |

A part is cut where something is drawn below it and the clip reads: a clip that is blended as a whole is a part of its own; a clip with
a backdrop filter starts a part that takes the clips above it, which are drawn over its filtered backdrop; a clip that needs the last
resort takes the clips above it as well, whatever they read, since the page draws them over the same picture. A run of clips at the
bottom of the frame, with nothing under it, is not asked about styles at all.

The last resort has the page do it. The engine reads back what Beutl has drawn so far, brings it to the page's pixels, in sRGB and at the
density of the render, and puts it in the second frame of the page's shared memory (`HtmlRenderFrameRequest.BackdropSlot`, with its
size in `BackdropWidth` and `BackdropHeight`; the page's buffer holds two frames for it). The worker serves the picture to the page
under a name of the page's own origin (`/.beutl-backdrop`, which no file of the folder can take), and a script reads it into a canvas
(`#hf-backdrop`) that is the first child of the composition's root, fixed to the viewport, and the lowest layer of the stacking context
it is in. The clips' blend modes and backdrop filters see it as they see anything painted before them. The frame is taken, the canvas is
taken away, and the engine puts the frame back over the pixels the picture came from, replacing them, sample for sample. The page's file
is not touched, and the page needs no API for it: the canvas exists only while the frame is drawn. The frame holds what was under the
clips at that moment, so it is never kept, and a frame that has one is drawn again whenever it is asked for. It is the slowest way to draw a
clip: the whole surface is read back, converted, written, copied into the page and drawn again.

What stays approximate where Beutl does it: the functions of a backdrop filter run on the encoded values that a browser applies them
to (Beutl's `Gamma` of 2.2 goes before and after them, a plain power that is off the curve of sRGB by a couple of levels in the darkest
tones), so a blur, an `invert` or a `brightness` gives the page's own tones to within a few levels. Beutl composes in linear light, so
the blend modes other than `multiply` differ from the browser's, and so does a clip's own picture where it is translucent: the 15 % white
of a frosted panel is lighter over a dark color in the scene than in the page, as is any translucent clip that Beutl composes across a
split. A backdrop filter's blur reads past the border of the box, where the browser repeats the edge. A clip with both a blend mode and a
backdrop filter has its backdrop filtered and then the clip blended. The last resort brings what is under the page to 8 bits of sRGB, so a
value above 1 of an HDR scene is clamped in the page's area.

### A page that is as it was

A page that does not change from one frame to the next has no need to be drawn for each of them, and drawing it is slower than it
looks: the browser is sent begin frames at 60 per second, and a page that has nothing new to paint and is asked again within about
10 ms of its last paint takes two of them, 37 ms, however simple it is. So the worker tells, after the seek, whether the page is as it
was when it drew the frame that the host holds, and draws nothing where it is.

Every frame the worker draws has a `stamp`, and a request may carry the stamp of the frame of the same parts (`since`); the answer is
the frame, or `unchanged`, which says that the frame of `since` is the frame of this time. What is compared is the state of the page,
and a watch that the worker installs in every document before its scripts run keeps it. The state is a count that goes up whenever
anything that can change a pixel is seen to have changed since the question before:

- a write of the page's own scripts to the document (a `MutationObserver` of the whole document, with the old values, so that a write that
  puts back what was there, and a text that is replaced by an equal one, are not a change);
- a style sheet that is not what it was, or an animation that is not where it was (its phase, progress and iteration, which the seek sets);
- a script that scrolled something, a form control that holds another value, a font that was added;
- a style sheet that a script turned off or gave other media; the target and the composite mode of an animation, and the keyframes and
  timing of an animation that a script made (`element.animate()`, `new Animation()`), which a script can replace while no rule, no node
  and no progress changes. The keyframes of a CSS animation or transition are those of the style sheet, and are watched as part of it:
  an `@keyframes` rule that is edited is a change, and `setKeyframes()` on one of these animations is not seen.

The worker's own writes (the isolation style, the picture behind the clips) are left out. Whatever moves without a write, or is not seen,
makes the page one that cannot be told, and its frames carry no stamp, so they are drawn every time as they were: a canvas, a video, an
audio, a frame, an animation that runs on its own, a callback of an animation frame that is pending (a loop that copies what the seek
stored, and a seek that leaves its writes to a frame: the question is asked before the next frame, which is where the page would do
it), a font or a picture that is still loading, a shadow tree, a box that is observed (`ResizeObserver`,
`IntersectionObserver`), a style sheet of more than 4000 rules, more than 64 animations that a script made. The cases the watch does not
see are a seek that defers its writes to a timer, state that is not written (focus, a selection, a popover), and `setKeyframes()` on a
