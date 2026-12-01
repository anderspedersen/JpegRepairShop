# JPEG Repair Shop user guide

This guide explains why a JPEG that looks ruined can often be repaired, and how to do it with JPEG Repair Shop.

- [How a JPEG is stored](#how-a-jpeg-is-stored)
- [Why a corrupt file can often be recovered](#why-a-corrupt-file-can-often-be-recovered)
- [Getting started](#getting-started)
- [Fix all: lining up rows](#fix-all-lining-up-rows)
- [Filling the holes](#filling-the-holes)
- [Colours and garbage rows: Fix section colours](#colours-and-garbage-rows-fix-section-colours)
- [Repairing by hand](#repairing-by-hand)
- [Bad MCUs and marks](#bad-mcus-and-marks)
- [Damaged headers and ransomware](#damaged-headers-and-ransomware)
- [Repairing a whole folder](#repairing-a-whole-folder)
- [Saving](#saving)
- [Controls](#controls)
- [Tips](#tips)

## How a JPEG is stored

A JPEG file starts with a **header** that describes the picture (size, colours, the tables needed to decode it),
followed by the **image data**.

The picture is cut into small blocks called **MCUs**, typically 8 × 8 or 16 × 16 pixels. The MCUs are stored one
after another, left to right and row by row, with nothing in between. There is no "new row starts here" in the
file: the decoder only knows where an MCU goes by counting.

![A small piece of a photo with its MCU grid drawn on top. Each MCU is numbered in the order it is stored: left to right, then the next row.](images/mcu-order.png)

To save space, the overall brightness and colour of each MCU is stored as a **change from the MCU before it**,
not as a value of its own.

## Why a corrupt file can often be recovered

When a file is damaged, some bytes of the image data are lost, overwritten, or garbage ends up in the middle.
Picture viewers then show grey from that point, or a picture where everything below is shifted sideways and has
the wrong colours. It looks ruined, but usually it is not:

- **The data after the damage is still fine.** The decoder reads a little nonsense at the damaged spot, but soon
  gets back in step and decodes the rest of the picture correctly.
- **It just ends up in the wrong place.** Because the decoder counts MCUs to know where they go, every MCU after
  the damage lands a few places too early or too late.
- **And with the wrong colour.** Because brightness and colour are stored as changes from the MCU before, one
  error is carried on to everything after it.

![Left: a piece of a picture, MCUs numbered by where they belong. Right: the same piece after 3 MCUs were lost: every later MCU has moved 3 places back, so the lamp post is broken off and moved left, and everything after the damage has a yellow tint.](images/lost-mcus.png)

So repairing a picture is mostly a matter of moving the MCUs back into place and correcting the colours. The few
MCUs that were really lost can be filled in from the picture around them.

A picture that was edited, re-saved or re-uploaded after it was damaged usually cannot be repaired, and
progressive JPEGs are not supported.

## Getting started

Open a file with **Open…** (Ctrl+O) or drop it on the window. Work on a copy and keep the original.

![The main window before a file is opened](images/main-window.png)

The picture fills most of the window. The panel on the right shows the MCU under the cursor and the selected MCU
enlarged, the repair buttons, and a list of problems found in the file. MCUs with invalid data are shown in red.

Let's see how simple a repair can be, using [lost-data.jpg](examples/lost-data.jpg). It is damaged in several
places: at each one, everything after it is shifted sideways and gets a different colour:

![lost-data.jpg as it is: from several places down the picture, everything is shifted sideways and has a different colour](examples/lost-data.jpg)

For most pictures, start with **Fix all…** (Ctrl+Shift+D).

## Fix all: lining up rows

In an intact picture each row of MCUs joins smoothly onto the row above it. Where something went wrong, it
doesn't. **Fix all…** (Ctrl+Shift+D) puts everything back in line: it removes the garbage, inserts grey blanks where
data was lost, and fixes the colours.

On large pictures this takes a minute or two; the window shows how far it has got. You can **Pause** to look at the
picture so far, or **Stop** at any time; stopping keeps the fixes applied so far. Every fix can be undone with Ctrl+Z.

Fix all starts with **Fast** search, which is enough for most pictures. If parts are still out of place, choose
**Slow** or **Very slow** in the Fix all window: it tries more possibilities, but takes longer. Fix all then undoes
what it has done so far and starts again. Your choice is kept until you close JPEG Repair Shop.

After Fix all, lost-data.jpg is back in one piece:

![lost-data.jpg after Fix all: the picture is in place, with a few small grey stripes](images/lost-data-fixed.png)

Look closely and you'll see a few small grey stripes. Those are places where data was really lost: Fix all inserts
grey blank MCUs there, so that everything after them lines up again. Next to them there are often a few MCUs of
garbage from the damaged data. Tick **Show bad MCUs** to outline in orange what JPEG Repair Shop thinks needs repair:

![The same picture with Show bad MCUs on: the grey stripes and the MCUs that look like garbage are outlined in orange](images/lost-data-bad-mcus.png)

Telling garbage from real picture is guesswork: JPEG Repair Shop looks at how well each MCU fits in with its
neighbours. It can miss some garbage, especially where it happens to fit in, and it can outline good MCUs in a busy
part of the picture. Have a look yourself; see [Bad MCUs and marks](#bad-mcus-and-marks) for how to correct it.

## Filling the holes

The grey blanks and the garbage can't be repaired: that part of the picture is gone. What you can do is fill it in.
**Fill bad MCUs** (Ctrl+Shift+I) replaces every MCU outlined in orange with content made up from the picture around
it. It fills exactly what is outlined, so garbage that wasn't spotted stays, and good MCUs that were outlined by
mistake are replaced too:

![lost-data.jpg after Fill bad MCUs: the grey stripes are gone](images/lost-data-infilled.png)

Because the fill is made from the picture around each hole, do it last, when everything is in place and the colours
are right.

For many pictures, Fix all followed by Fill bad MCUs is all it takes. The rest of this guide is for damage
those two don't handle.

## Colours and garbage rows: Fix section colours

Fix colours matches the colours to **the row just above**. If that row is garbage, the colours are matched to the
garbage, and the result can be way off.

![garbage-band.jpg: a band of garbage, with wrong colours below it](images/garbage-band.png)

**Fix section colours** (Shift+F) is for this case. It compares the overall colours of a section with several rows
further up, skipping the garbage, and adjusts the section, and everything after it, to match.

1. Select an MCU in the part with the wrong colours and choose **Fix section colours** (Shift+F).
2. Choose how many **rows to look upwards** and click **Fix**.

![The Fix section colours window](images/section-colours-window.png)

It works best when the area above looks like the section (the same lawn, the same sky). Because it also changes
everything after the section, work from the top of the picture down.

### What a section is

A **section** is a run of good MCUs around the selected MCU. It ends where it meets a bad MCU (red, orange, blank
or missing), in both directions. Tick **Section** in the toolbar to see it outlined in cyan.

If the section reaches further up than the part with wrong colours, mark the first MCU with wrong colours as bad
(B). The section then starts right after it.

## Repairing by hand

Select an MCU by clicking it (or with the arrow keys), then:

- **Insert blank** (Insert) adds a grey MCU here; everything after moves one place right. Use where data was lost.
- **Remove** (Delete) removes this MCU; everything after moves one place left. Use on garbage.
- **Fix colours** (F) matches the colours from here on to the row above.
- **Y, Cb, Cr**: adjust brightness and colour from here on by hand.

A typical manual repair: find the first MCU where the picture goes wrong, insert or remove MCUs there until the
rest lines up, then fix the colours from the same MCU.

## Bad MCUs and marks

Tick **Show bad MCUs** to see what needs repair:

| Colour | Meaning |
|---|---|
| Red | Invalid data |
| Faint red with a cross | No data: the file ran out |
| Orange | Looks like garbage (or marked bad by you) |
| Blue | Blank MCU you inserted |
| Green | Filled in from the picture around it |

Orange MCUs are only a guess, based on how well each MCU fits in with its neighbours. It catches most garbage, but
not all of it, and now and then it flags a good MCU in a busy part of the picture. Since several tools rely on it
(Fill bad MCUs, Fix section colours and the colour fixes), it is worth correcting. Press **B** (or use **Mark** in
the panel) to mark the selected MCU as bad or not bad. A red MCU whose picture still looks fine can also be marked not bad, so it is used
like a good one.

## Damaged headers and ransomware

The header is the small part at the start of the file that says how big the picture is and how to decode it. If it
is damaged or missing, the picture can't be shown as it is. Often the picture itself is still there, though, and
JPEG Repair Shop can rebuild the header for it.

This also works for photos encrypted by ransomware that only scrambles the start of each file, such as
**STOP/Djvu**: to JPEG Repair Shop, that is just a header (and the top of the picture) that is missing.

> For ransomware, first check whether the files can be decrypted. If the attack used an "offline key", Emsisoft's
> free STOP Djvu decryptor can restore the whole file. Keep the encrypted files either way: JPEG Repair Shop never
> changes them.

### 1. Open the picture

Open the file as usual. JPEG Repair Shop notices that the header is broken (or that the file was encrypted) and
rebuilds it: it keeps whatever is still readable, fills in the rest with the settings almost every camera and phone
uses, and tries out picture layouts until the picture decodes cleanly. This usually takes a few seconds:

![The recovery window while it searches, with a progress bar](images/ransomware-searching.png)

When it is done, the window says the picture was decoded and the picture appears behind it:

![The window after decoding: "The picture was decoded successfully", with Select reference photo… and Close](images/ransomware-decoded.png)

What you get depends on how much was lost:

- **Only the header is damaged**: the whole picture comes back. If parts of the header had to be guessed, the
  contrast or colours may be slightly off.
- **The start of the picture is gone too** (always the case with ransomware, which encrypts the first 150 KiB):
  the top of the picture is lost and shown grey. How much depends on the file size, from a thin strip in a large
  photo to a third or more in a small one. The brightness and colours have to be guessed as well.

Any other damage further on in the picture is left as it is, so you can repair it with the usual tools afterwards.
What was found and what was guessed is listed under **Problems**.

If the picture can't be decoded at all, it was probably saved by an app (an editor or a messaging app) that uses
its own settings instead of the usual ones. A reference photo from the same app can help then.

### 2. Select a reference photo

Click **Select reference photo…** and choose an intact photo from the **same camera or phone, taken with the same
settings** (picture size and quality): for example another photo from the same day that was backed up or shared
earlier. JPEG Repair Shop decodes the picture again with that photo's settings, which gives the right contrast and
fine detail, and usually the right colours.

The example below is a small encrypted picture (1600 × 1200 pixels, under 0.5 MB), so the encrypted 150 KiB is a
large part of it and about a third of the picture is lost. Photos from modern cameras and phones are usually
several MB, and there the same 150 KiB is only a thin strip at the top.

Here is the example after selecting a reference photo, next to the original picture before it was encrypted:

![Left: the original picture. Right: the encrypted copy recovered with a reference photo: the same picture and colours, except for the top third, which was in the encrypted part and is grey](images/ransomware-compare.jpg)

You can try several reference photos one after another; the window stays open until you close it. If you don't
have one, the result from step 1 is often usable as it is.

If the reference photo's header is exactly as big as the damaged picture's was (common for photos from the same
camera with the same settings), JPEG Repair Shop notices, and the colours come out exactly right.

### 3. Adjust the colours by hand

When the start of the picture was lost, expect the colours to be a bit off: the values that the brightness and
colour of the whole picture are measured from were at the start, so JPEG Repair Shop has to guess them, also when
you use a reference photo. The guess is usually close, but rarely exact.

If you want, you can correct them by hand: select the first MCU of the recovered part (top left, just below the grey
area) and adjust **Y** (brightness), **Cb** (blue to yellow) and **Cr** (red to green). Each change applies from the
selected MCU onwards, so the whole recovered picture follows.

![The Y, Cb and Cr controls in the panel on the right](images/ransomware-adjust.png)

## Repairing a whole folder

When there are many damaged pictures, **Repair a whole folder…** on the start screen (shown when no picture is open)
repairs them all in one go. Choose the folder with the pictures and where the repaired ones should go (by default a
**Repaired** folder inside it). The originals are never changed.

Each picture gets the same treatment you would give it by hand: **Fix all** at the speed you choose (Fast, Slow or
Very slow, as in the Fix all window), then, if ticked, **Fill bad MCUs**. Pictures with a damaged header, or encrypted
by ransomware, are rebuilt first; choose a **reference photo** from the same camera or phone, taken with the same
settings, to get their colours and size right. Pictures where nothing needed doing are copied unchanged.

Normally only files ending in .jpg, .jpeg, .jpe or .jfif are repaired. Tick **Try every file, whatever its name ends
with** for files a recovery tool gave odd names (.dat, .chk, no ending) or that ransomware renamed: every file in the
folder is then tried, and the repaired ones are saved with a .jpg ending (photo.jpg.boot becomes photo.jpg). Files that
aren't pictures simply show up as failed.

The window lists every picture with its result, and the log beside it says what was done to each one. The log is also
saved in the output folder, with every single fix listed. **Skip picture** moves on to the next picture, **Stop** ends
the run; the picture being worked on is then not saved.

The automatic repair is a good first pass. Open the results that still look wrong and finish them by hand.

## Saving

**Save as…** (Ctrl+S) saves the repaired picture as a new file, keeping EXIF and other information.
**Reload** (F5) throws away all repairs.

## Controls

| Action | How |
|---|---|
| Open a file | Ctrl+O, or drop a file on the window |
| Save as a new file | Ctrl+S |
| Reload, discarding repairs | F5 |
| Undo / redo | Ctrl+Z / Ctrl+Y |
| Zoom | Mouse wheel, or + and − |
| Fit to window / actual size | Ctrl+0 / Ctrl+1 |
| Pan | Drag the picture |
| Select an MCU | Click it, or use the arrow keys; Esc clears it |
| Fix all | Ctrl+Shift+D |
| Fill bad MCUs | Ctrl+Shift+I |
| Fix section colours | Shift+F |
| Fix colours | F |
| Insert blank MCU | Insert |
| Remove MCU | Delete |
| Mark MCU bad / good | B |
| Adjust Y, Cb, Cr | − and + (hold to speed up), or mouse wheel over the value (Shift: 10 at a time) |

## Tips

- **Keep the original file.** Some repairs can only be done from the original damaged data. This goes for
  ransomware-encrypted files too: a decryptor may become available later.
- **Use the file straight from the camera or memory card.** A copy that was re-saved or re-uploaded after the
  damage usually can't be repaired.
- **Start with Fix all, then look it over.** Undo what went wrong, fix the rest by hand, and fill the holes last.
- **Work from the top down.** Every change also affects everything after it.
