/* SPDX-License-Identifier: MIT
 * kiln.render v9 (client only): per-frame drawing for mods on top of the game's picture, in screen space and at world
 * positions; v2 (0.2.0-dev.30.3, appended) outlines an entity's model with the game's own highlight. Registered by kiln-ui.dll next to kiln.ui (native/core/abi/services/kiln_ui.h), whose overlay frame it
 * draws into. Usage: docs/kiln/render.md. RE: docs/re/client-render.md ("The camera").
 *
 * Frames
 *  - Drawing happens inside a kiln.ui frame callback (kiln_ui.h subscribe_frame): the game's render thread, once per
 *    presented frame while the overlay draws. acquire_frames asks for a frame at every present (as a HUD line would);
 *    release gives it back (it does not unsubscribe the callback). Before unloading, unsubscribe from outside a callback,
 *    then release the frame handle, before revoking the owner. Unsubscribe waits for an in-flight frame callback;
 *    owner_revoke cancels its callbacks and releases frame demand without waiting. acquire_frames and outline return
 *    KILN_ERR_REVOKED for a retired owner. With nothing acquired and nothing else on the overlay the presents pass through
 *    untouched.
 *  - A frame that draws nothing records no GPU work (kiln.ui skips the submit when ImGui's draw data is empty), so a
 *    per-frame callback that only computes costs CPU time only.
 *  - Everything below is drawn on ImGui's background list: under every Kiln window, screen, HUD line and toast, over
 *    the game's picture (including the game's own HUD).
 * Camera
 *  - The view the game renders with, as the client wrote it this frame (the local player's camera: position, rotation,
 *    vertical field of view, aspect, near and far planes). Read on the game's main thread by a hook where the client
 *    fills it (feature render.camera); camera() returns the latest copy on any thread. Camera shake is not included.
 *  - Spaces: world metres, x east, y up, z north (left-handed); camera space x right, y up, z forward (+z = into the
 *    screen). Pixels: origin top left, y down.
 * Threads: draw functions only inside a frame callback (elsewhere they do nothing); camera, world_to_screen, status,
 * acquire_frames, release: any thread.
 * Outlines (v2, appended after image; check header.size >= offsetof(KilnRenderApi, outline_status) + sizeof(void*))
 *  - The game draws every render instance with a highlight group (keen::HighlightColorIndex, a byte on the instance) and
 *    colours each group from its palette (keen::HighlightColorPaletteSettings in the RenderSystemResource). The game uses
 *    InvalidState 1, ValidState 2 and MutedState 3 for the building cursor's hovered entity (and the ConstructionCursor
 *    preview); Group1 to Group3 (4 to 6) are transparent in its palette and unused; Group4 (7) is orange and unused by the
 *    game itself. RE: docs/re/client-render.md "Highlight groups (outlines)".
 *  - Each distinct (colour, pulse) pair in use takes one highlight group, which Kiln colours itself (a pulse breathes the
 *    colour). Group1 (4) and Group2 (5) are Kiln's. Since 1.0 a third and a fourth pair take Group3 (6) and Group4 (7)
 *    while no other tool uses them (Greeneye's Quick Deposit uses 6, Find 7, The Worst Map Mod 4, 5 and 7): a tool that
 *    sets one, 4 and 5 included, gets it back at once, and Kiln's outlines move to another group or share. A pair without a group of its own
 *    shares the group whose colour is nearest (reported as merged). outline_colors reads how many there are now.
 *  - outline(owner, entity, opts, out): asks for an outline of the client-world entity (a replicated entity has the
 *    server's id) until outline_remove, outline_clear, duration_ms, the entity's despawn or the end of the client world.
 *    Requests on one entity: the highest priority wins, then the newest; the others wait (state WAITING, reason
 *    OUTSHONE) and take over when it goes. When more (colour, pulse) pairs are in use than groups, the pairs of the highest
 *    priority winners (then the newest) keep the groups. The game's own highlight wins over every mod unless the
 *    player's kiln.json "ui": {"outlines": "mods-first"} says otherwise; "off" turns mod outlines off (requests are
 *    accepted and wait). Mods-first covers only the game's groups 1 to 3: an instance another tool lit is never taken.
 *  - Mechanism: the first request installs, on the game's main thread at a safe point, a checked mid hook after each of the
 *    renderer's two colour conversions of Group1 and Group2 (feature ui.world_outline) and an After stage on the client
 *    world's dynamic_render_model program (kiln.world game_program_wrap). That stage, once per client step on the world's
 *    thread, sets and restores the group of each outlined entity's model instance through the renderer's own setter, the
 *    way the game's render programs do. It only takes an instance whose group is 0 or Kiln's, and gives it back to 0 when
 *    the outline ends (unless someone else changed it since). With no request left the stage is removed again; the
 *    palette hooks then pass the game's colours through. Nothing is installed for a player whose mods never ask. While
 *    more pairs are wanted than those two groups can show, or another tool redirected one of their conversions, Kiln also
 *    watches the renderer's setter, to see which groups other tools use.
 *  - Entities drawn through ModelComponent (props, chests, stations, NPCs, creatures, dropped items) can be outlined;
 *    voxel models and the terrain cannot (state WAITING, reason NO_MODEL). The game's highlight is drawn with the model
 *    and hidden by what stands in front of it. Through walls: KILN_RENDER_OUTLINE_THROUGH_WALLS (a silhouette the caller
 *    draws) and, since 1.0, KILN_RENDER_OUTLINE_COPY (the living shape, drawn by the game).
 *  - Threads: every outline function on any thread. */
#ifndef KILN_RENDER_H
#define KILN_RENDER_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_RENDER_SERVICE "kiln.render"
#define KILN_RENDER_VERSION 9u /* v2: outlines (0.2.0-dev.30.3); v3: THROUGH_WALLS and outline_info's position
                                  (0.2.0-dev.30.5, no new member); v4: text_styled (0.2.0-dev.32.2); v5: outline_shape
                                  and outline_shape_status, the model shape of a through-walls request (0.2.0-dev.32.13);
                                  v6: image_quad and render textures with frame capture (0.2.0-dev.32.14); v7: world
                                  faces tested against the scene depth (0.2.0-dev.32.16); v8: gpu_frames, the game's GPU
                                  frame clock (0.2.0-dev.32.17); v9: KILN_RENDER_OUTLINE_NO_SHAPES (0.2.0-dev.32.28, no new
                                  member) */

/* text flags */
enum {
    KILN_RENDER_TEXT_SHADOW = 1u,      /* a dark copy one pixel down-right */
    KILN_RENDER_TEXT_OUTLINE = 2u,     /* a dark outline (four copies) */
    KILN_RENDER_TEXT_CENTER_X = 4u,    /* x is the text's centre */
    KILN_RENDER_TEXT_CENTER_Y = 8u,    /* y is the text's middle */
    KILN_RENDER_TEXT_RIGHT = 16u,      /* x is the text's right edge */
};

/* Game text styles (v4, since 0.2.0-dev.32.2). Kiln-owned ids, not game reflection names. */
enum {
    KILN_TEXT_STYLE_NONE = 0,
    KILN_TEXT_STYLE_PLAYER_NAME = 1,
    KILN_TEXT_STYLE_MAP_PLAYER_NAME = 2,
    KILN_TEXT_STYLE_MAP_LABEL = 3,
    KILN_TEXT_STYLE_PLACE_NAME = 4,
    KILN_TEXT_STYLE_BOSS_NAME = 5,
    KILN_TEXT_STYLE_TITLE = 6,
    KILN_TEXT_STYLE_NOTICE = 7,
    KILN_TEXT_STYLE_HINT = 8,
    /* Kiln's game-look type scale (kiln.ui.theme): the design's styles in the game's faces, sized in UI
     * units at the UI scale (kiln_ui_theme.h KilnUiScale) and the player's text scale; a mod's push_tokens changes them
     * for its own drawing. Older kiln.render draws them as NONE. */
    KILN_TEXT_STYLE_UI_FIRST = 32,
    KILN_TEXT_STYLE_UI_SCREEN_TITLE = 32,  /* 46, bold capitals, tracked 0.035 em */
    KILN_TEXT_STYLE_UI_WINDOW_TITLE = 33,  /* 43, bold: window and detail titles */
    KILN_TEXT_STYLE_UI_SUBSECTION = 34,    /* 30, bold */
    KILN_TEXT_STYLE_UI_LIST_NAME = 35,     /* 25, bold: a row's name */
    KILN_TEXT_STYLE_UI_BODY = 36,          /* 24, regular */
    KILN_TEXT_STYLE_UI_CONTROL = 37,       /* 21, regular: values, choices, hints */
    KILN_TEXT_STYLE_UI_SECONDARY = 38,     /* 18, regular, secondary colour */
    KILN_TEXT_STYLE_UI_CAPTION = 39,       /* 16, bold capitals, tracked 0.095 em */
    KILN_TEXT_STYLE_UI_MARK = 40,          /* 14, bold capitals, tracked 0.095 em, gold */
    KILN_TEXT_STYLE_UI_TAB = 41,           /* 18, bold capitals, tracked 0.045 em */
    KILN_TEXT_STYLE_UI_BUTTON = 42,        /* 21, bold, the buttons' cream */
    KILN_TEXT_STYLE_UI_KEYCAP = 43,        /* 15, bold, dark: a key cap's legend */
    KILN_TEXT_STYLE_UI_PLACEHOLDER = 44,   /* 22, italic: an empty field's hint */
    KILN_TEXT_STYLE_UI_LAST = 44,
};

typedef struct KilnRenderCamera {
    uint32_t size;          /* set to sizeof(KilnRenderCamera) before calling camera() */
    uint8_t valid;          /* a camera was written in the last 500 ms (may remain valid briefly after leaving play) */
    uint8_t available;      /* the camera hook runs on this build (feature render.camera) */
    uint8_t reserved[2];
    double position[3];     /* metres */
    float rotation[4];      /* quaternion x y z w: camera space -> world (rotate (0,0,1) for the view direction) */
    float fov_y;            /* vertical field of view, radians */
    float aspect;           /* width / height the game projects with */
    float near_plane, far_plane; /* metres */
    float distance;         /* the third-person camera's distance from its pivot (the character), metres */
    float reserved2;
    uint64_t frame;         /* camera writes since start (one per client frame) */
    uint32_t age_ms;        /* since the last write */
    uint32_t reserved3;
} KilnRenderCamera;

typedef struct KilnRenderStatus {
    uint32_t size;          /* set to sizeof(KilnRenderStatus) before calling */
    uint8_t camera;         /* feature render.camera hooked */
    uint8_t camera_valid;   /* see KilnRenderCamera.valid */
    uint8_t reserved[2];
    uint32_t frame_holders; /* acquire_frames handles held */
    uint64_t camera_frames; /* camera writes seen */
    uint64_t draws;         /* draw calls since start */
} KilnRenderStatus;

/* ---- outlines (v2) ---- */
/* KilnRenderOutline.flags */
enum {
    KILN_RENDER_OUTLINE_PULSE = 1u, /* the colour breathes (1.2 s period, 40 % to 100 % brightness) */
    /* 0.2.0-dev.30.5: also seen through walls. The game's highlight is depth-tested with the model (no flag of the game
     * draws it through walls: docs/re/client-render.md "Through walls"), so kiln.render only reads the entity's position
     * for this request at each client step (its RenderTransform's first WorldTransform, as kiln.markers' client anchors
     * do; outline_info's position) and Kiln.Ui draws a screen-space silhouette on its own UI layer. A kiln-core before
     * 0.2.0-dev.30.5 refuses the flag (KILN_ERR_INVALID_ARGUMENT). */
    KILN_RENDER_OUTLINE_THROUGH_WALLS = 2u,
    /* 0.2.0-dev.32.28 (v9, no new member): with THROUGH_WALLS, kiln.render reads no model shape for this request: the caller
     * draws the box (Kiln.Ui's SilhouetteShape.Box) and has no use for the mesh, and the stage's reads of the entity's model
     * instance are skipped (outline_shape answers KILN_RENDER_SHAPE_NONE for the request). The entity's position is still read
     * for outline_info. The model is still read for the entity while another live request on it has THROUGH_WALLS without
     * this bit. Without THROUGH_WALLS the bit does nothing. A kiln-core before v9 refuses the flag
     * (KILN_ERR_INVALID_ARGUMENT, like any unknown flag): send it only when header.version >= 9. */
    KILN_RENDER_OUTLINE_NO_SHAPES = 4u,
    /* 1.0, with THROUGH_WALLS (alone it is refused): the entity's own model through walls, moving as it moves. While the
     * outline shows, the renderer draws the model a second time on the same animation, shrunk toward the eye so that it
     * covers the same pixels in front of the walls. The copy goes when the entity dies or loses its model, when the
     * outline ends or is outshone, when the mod unloads and when the world ends. Every copy is drawn by the graphics card
     * like one more creature: use it for a few. Equipment that is a model of its own is not copied. outline_copy says
     * what became of it. Send the flag only when the table has outline_copy (an older kiln-core refuses it). */
    KILN_RENDER_OUTLINE_COPY = 8u,
};
/* KilnRenderOutlineInfo.state */
enum {
    KILN_RENDER_OUTLINE_WAITING = 0, /* accepted, not shown now (reason says why) */
    KILN_RENDER_OUTLINE_SHOWN = 1,   /* the entity's model shows this request's colour */
    KILN_RENDER_OUTLINE_GAME = 2,    /* the game's own highlight (or another tool's group) shows instead, for now */
    KILN_RENDER_OUTLINE_ENDED = 3,   /* over for good (reason says why); the handle stays valid for outline_info */
};
/* KilnRenderOutlineInfo.reason */
enum {
    KILN_RENDER_OUTLINE_OK = 0,
    KILN_RENDER_OUTLINE_PENDING = 1,     /* WAITING: not applied yet (the next client step), or no client world */
    KILN_RENDER_OUTLINE_OUTSHONE = 2,    /* WAITING: another request on the entity wins (priority, then newest) */
    KILN_RENDER_OUTLINE_NO_MODEL = 3,    /* WAITING: the entity has no model instance now (hidden, not streamed, voxel) */
    KILN_RENDER_OUTLINE_SWITCHED_OFF = 4, /* WAITING: the player's kiln.json "ui": {"outlines": "off"} */
    KILN_RENDER_OUTLINE_REMOVED = 16,    /* ENDED: outline_remove or outline_clear */
    KILN_RENDER_OUTLINE_DESPAWNED = 17,  /* ENDED: the entity is gone from the client world */
    KILN_RENDER_OUTLINE_WORLD = 18,      /* ENDED: the client world ended (left the game, joined another) */
    KILN_RENDER_OUTLINE_EXPIRED = 19,    /* ENDED: duration_ms ran out */
    KILN_RENDER_OUTLINE_OWNER = 20,      /* ENDED: the owner was revoked (its mod unloaded) */
    KILN_RENDER_OUTLINE_FAILED = 21,     /* ENDED: the mechanism stopped (a hook or the stage failed); status says why */
};

typedef struct KilnRenderOutline {
    uint32_t size;        /* set to sizeof(KilnRenderOutline) */
    uint32_t rgba;        /* 0xRRGGBBAA; alpha 0 is refused */
    int32_t priority;     /* among mods' requests on the same entity: higher wins; ties: the newest. Also which colours
                             keep a group of their own when more are in use than there are groups */
    uint32_t flags;       /* KILN_RENDER_OUTLINE_* */
    uint32_t duration_ms; /* 0 = until removed */
    uint32_t reserved;    /* 0 */
} KilnRenderOutline;

typedef struct KilnRenderOutlineInfo {
    uint32_t size;      /* set to sizeof(KilnRenderOutlineInfo) before calling */
    uint32_t state;     /* KILN_RENDER_OUTLINE_WAITING / _SHOWN / _GAME / _ENDED */
    uint32_t reason;    /* KILN_RENDER_OUTLINE_* reason */
    KilnEntity entity;
    uint32_t group;     /* the game's highlight group this request's colour uses now (4 to 7), 0 when none */
    uint32_t merged;    /* 1: more colours are in use than groups, this one shows with another's group */
    /* 0.2.0-dev.30.5 (record 56 bytes; a 24-byte record is still answered, without these): for a THROUGH_WALLS request, the
     * entity's position in metres at the latest client step (position_ok 1), else position_ok 0 (no such request, the
     * entity not here or its transform not readable now) and the position zero. position_step: the client step it is of. */
    uint32_t position_ok;
    uint32_t position_step;
    double position[3];
} KilnRenderOutlineInfo;

typedef struct KilnRenderOutlineStatus {
    uint32_t size;      /* set to sizeof(KilnRenderOutlineStatus) before calling */
    uint8_t available;  /* feature ui.world_outline resolved and the mechanism has not failed (kiln.world's wrap of
                           the client world's programs is asked for at the first request) */
    uint8_t installed;  /* the palette hooks are in */
    uint8_t staged;     /* the After stage on dynamic_render_model is active */
    uint8_t setting;    /* the player's kiln.json ui.outlines: 0 game-first (default), 1 mods-first, 2 off */
    uint32_t requests;  /* live requests (not ended) */
    uint32_t entities;  /* distinct entities with a live request */
    uint32_t shown;     /* entities whose model shows a Kiln group now */
    uint32_t game;      /* entities where the game's (or another tool's) highlight shows instead */
    uint32_t no_model;  /* entities without a model instance now */
    uint64_t sets;      /* renderer setter calls Kiln made (applies and restores) */
    uint64_t steps;     /* client steps the stage worked in */
    char detail[160];   /* why outlines are off or failed, in words, NUL-terminated; "" when all works */
} KilnRenderOutlineStatus;

/* The colour of one request (1.0): what it asks for, and what its model shows now (another request's colour while it is
 * merged; 0 while it is not shown). */
typedef struct KilnRenderOutlineColor {
    uint32_t size;        /* set to sizeof(KilnRenderOutlineColor) before calling */
    uint32_t rgba;        /* 0xRRGGBBAA */
    uint32_t pulse;       /* 1: the colour breathes */
    uint32_t shown_rgba;
    uint32_t shown_pulse;
    uint32_t reserved;
} KilnRenderOutlineColor;

/* How many outline colours can show at once now (1.0). A colour with and without a pulse counts as two. */
typedef struct KilnRenderOutlineColors {
    uint32_t size;      /* set to sizeof(KilnRenderOutlineColors) before calling */
    uint32_t room;      /* distinct colours that can show at once now: up to 4, fewer while other tools hold groups, 0 when they hold all */
    uint32_t used;      /* groups Kiln's outlines have now */
    uint32_t wanted;    /* distinct colours the outlines ask for now; more than room: some share */
    uint32_t taken;     /* of the four groups, how many another tool uses now (looked at while more than two are wanted, or another
                         tool converts the colours of Kiln's own two) */
    uint32_t reserved;
    char detail[160];   /* why there are only two on this build, NUL-terminated; "" otherwise */
} KilnRenderOutlineColors;

/* KilnRenderOutlineCopy.state (1.0) */
enum {
    KILN_RENDER_COPY_NONE = 0,    /* the request asks for none, has ended or is not shown now */
    KILN_RENDER_COPY_SHOWN = 1,   /* the copy stands in front of the walls */
    KILN_RENDER_COPY_WAITING = 2, /* nothing to add now: the entity is behind the camera, or nearer than the player */
    KILN_RENDER_COPY_NO_ROOM = 3, /* max_copies are there already */
    KILN_RENDER_COPY_DEAD = 4,    /* the creature has died: its outline stays, the copy does not */
    KILN_RENDER_COPY_REFUSED = 5, /* the game made no copy of this model (tried again every two seconds or so) */
    KILN_RENDER_COPY_OFF = 6,     /* no copies on this build, or they stopped: detail says why */
};
typedef struct KilnRenderOutlineCopy {
    uint32_t size;        /* set to sizeof(KilnRenderOutlineCopy) before calling */
    uint32_t state;       /* KILN_RENDER_COPY_* */
    uint32_t copies;      /* copies in the scene now, of every mod */
    uint32_t max_copies;  /* at most this many at once */
    char detail[160];     /* why copies are off, in words, NUL-terminated; "" when they work */
} KilnRenderOutlineCopy;

/* ---- mesh shapes of through-walls requests (v5, since 0.2.0-dev.32.13) ----
 * For a THROUGH_WALLS request without NO_SHAPES (v9) whose outline shows (state SHOWN), kiln.render reads, once per client step inside the
 * render program that applies the outlines, the entity's model instance as the renderer holds it: its pose and its model
 * (the in-memory keen::RenderModel resource). The caller (Kiln.Ui) decodes the model's positions from its renderData
 * content blob and draws a silhouette in the model's shape. The instance's model and pose are reached as GreeneyeDS'
 * Quick Deposit and Find (MIT) reach them (sigdb client.d/outline.json, feature ui.world_outline.mesh); every layout of
 * the model, the mesh and the pose comes from kiln.types by name on the running build. */
/* KilnRenderOutlineShape.state */
enum {
    KILN_RENDER_SHAPE_OK = 0,         /* pose and head are of the entity's model instance at 'step' */
    KILN_RENDER_SHAPE_NONE = 1,       /* nothing now: not a THROUGH_WALLS request, one with NO_SHAPES, ended, not shown, or not read yet */
    KILN_RENDER_SHAPE_OFF = 2,        /* mesh shapes are off on this build (outline_shape_status' detail says why) */
    KILN_RENDER_SHAPE_UNREADABLE = 3, /* the instance's model or pose could not be read (out of range, faulted) */
};
typedef struct KilnRenderOutlineShape {
    uint32_t size;        /* set to sizeof(KilnRenderOutlineShape) before calling */
    uint32_t state;       /* KILN_RENDER_SHAPE_* */
    uint32_t step;        /* the client step the pose is of */
    uint32_t head_bytes;  /* the model head's length (below) */
    uint64_t model_key;   /* changes whenever the instance's model changes (FNV-1a 64 over the head) */
    double position[3];   /* the instance's position, metres */
    float rotation[4];    /* quaternion x y z w: model space -> world */
    float scale[3];
    uint32_t reserved;
} KilnRenderOutlineShape;
/* The model head: the keen::RenderModel resource as the game holds it in memory, from its first byte through the end of
 * its root struct and of its meshes and lods arrays (self-relative offsets intact; read it with kiln.types). */
typedef struct KilnRenderShapeStatus {
    uint32_t size;        /* set to sizeof(KilnRenderShapeStatus) before calling */
    uint8_t available;    /* feature ui.world_outline.mesh resolved, kiln.types has the layouts, nothing faulted */
    uint8_t reserved[3];
    uint32_t shapes;      /* entities whose shape was read at the latest client step */
    uint32_t reserved2;
    uint64_t reads;       /* model heads copied since start (a head is copied again only when its model changes) */
    char detail[160];     /* why mesh shapes are off, in words, NUL-terminated; "" when they work */
} KilnRenderShapeStatus;
/* ---- render textures (v6, since 0.2.0-dev.32.14) ----
 * A render texture is a GPU picture Kiln owns on the overlay's Vulkan device, of a size fixed at texture_create
 * (1..4096 a side), drawn with every kiln.ui image call through texture_image's handle (and image_quad). Its pixels come
 * from frame captures: texture_capture asks for a part of the picture the game presents (the game's 3D view and its HUD
 * and menus, with Kiln's screen effects and blurred backdrop when they show, never Kiln's overlay: windows, HUD lines,
 * render-event drawings), scaled into the texture at Kiln's next overlay frame. No game memory, hook or function is used:
 * the copy is a Vulkan blit in the overlay's own command buffer, before it draws (kiln.ui asks the game's swapchains for
 * TRANSFER_SRC usage where the surface offers it, as kiln.screen does). A texture keeps the swapchain's pixel
 * format and encoding (8-bit sRGB, HDR10 or scRGB), so it draws back as it was captured; read-back pixels are converted to
 * 8-bit sRGB RGBA.
 * Lifetime: owner-scoped. texture_release ends one, texture_clear an owner's, the owner's retirement (its mod unloads)
 * all of its; every texture also ends when the client world it was made in stops or another starts. An ended texture's
 * GPU image is destroyed once no overlay frame in flight uses it. Ended handles answer texture_info (state ENDED) until
 * the owner's next texture_clear.
 * Limits: 16 live textures and 256 MiB per owner, 64 textures and 512 MiB in all are what was tested. Since 0.2.0-dev.33.42 nothing is
 * refused past them: Kiln writes one warning a mod in its log. What still refuses: a side over 4096, a graphics card with
 * no memory left, and kiln.ui's 960 overlay images.
 * Budget: per overlay frame at most 4 captures and 8,294,400 destination pixels (one 3840x2160 picture; the oldest waiting
 * one always goes), and at most 62,208,000 destination pixels a second in all; a repeating capture at most every 16 ms.
 * What does not fit waits, in the order asked (no younger one takes the second's room an older one waits for). A mod's own
 * pictures (0.2.0-dev.33.42, "pixel upload" below) wait in the same row and count the same.
 * Threads: every texture function on any thread.
 * World captures (KILN_RENDER_CAPTURE_WORLD, since 0.2.0-dev.33.3; no new table member, the row render.capture_world says
 * whether they work; an older kiln.render refuses the flag with KILN_ERR_INVALID_ARGUMENT): the picture comes from the
 * game's lit scene colour as the game hands it to its upscaler pass, before that pass, the game's post-processing and its
 * HUD (and never Kiln's overlay). Read at render size where the game's upscaler pass reads it (FSR 3, DLSS/DLAA or the
 * game's third upscaler kind: the same links on the pass and the render command executor as world faces' depth), copied
 * by a compute pass inside the game's own command buffer into Kiln's image. Anti-aliasing that does not upscale has no
 * such pass: a world capture is then refused (NO_WORLD_SOURCE), never replaced by a capture of the presented picture.
 * The texture's pixels are then always 8-bit sRGB RGBA (format VK_FORMAT_R8G8B8A8_UNORM holding sRGB-encoded values,
 * whatever the swapchain): the scene's linear colour clipped at 1 and encoded, without the game's tone mapping or colour
 * grading. A world capture is published at the first overlay frame of a present after the game frame that copied it
 * (that frame waits for the game's present), its read-back pixels once that overlay frame completed. Two images take
 * turns, so a copy never writes the image an overlay frame in flight samples. The budget, limits and lifetime are the
 * same as a capture of the presented picture's. */
/* KilnRenderTextureInfo.state */
enum {
    KILN_RENDER_TEXTURE_WAITING = 0,     /* no picture yet (or the last one is stale: reason says why) */
    KILN_RENDER_TEXTURE_READY = 1,       /* a picture is in it and draws: a capture, or one a mod set (0.2.0-dev.33.42) */
    KILN_RENDER_TEXTURE_ENDED = 2,       /* terminal: released, its owner retired, the world changed */
    KILN_RENDER_TEXTURE_FAILED = 3,      /* terminal: refused at creation (a limit) or its GPU image failed */
    KILN_RENDER_TEXTURE_UNAVAILABLE = 4, /* no render textures here (a server, the overlay off): detail says why */
};
/* KilnRenderTextureInfo.reason, and why a texture_capture, texture_set_pixels or texture_set_png was refused
 * (KilnRenderTextureInfo.refusal) */
enum {
    KILN_RENDER_TEXTURE_OK = 0,
    KILN_RENDER_TEXTURE_NO_BACKEND = 1,      /* a dedicated server or a process without Kiln's overlay */
    KILN_RENDER_TEXTURE_OVERLAY_OFF = 2,     /* Kiln's overlay does not draw with Vulkan in this session */
    KILN_RENDER_TEXTURE_UNREADABLE = 3,      /* the game's swapchain cannot be copied from (the surface offers no TRANSFER_SRC) */
    KILN_RENDER_TEXTURE_FORMAT = 4,          /* the swapchain's pixel format cannot be blitted on this GPU */
    KILN_RENDER_TEXTURE_RELEASED = 5,        /* ENDED: texture_release or texture_clear */
    KILN_RENDER_TEXTURE_OWNER = 6,           /* ENDED: the owner retired (its mod unloaded) */
    KILN_RENDER_TEXTURE_WORLD = 7,           /* ENDED: the client world it was made in stopped, or another started */
    KILN_RENDER_TEXTURE_DEVICE = 8,          /* ENDED: the game's Vulkan device went away or changed */
    KILN_RENDER_TEXTURE_GPU_MEMORY = 9,      /* FAILED: the graphics card had no memory for its image. refusal (a picture a
                                                mod set, 0.2.0-dev.33.42): it had none for that one, and the old picture stays */
    KILN_RENDER_TEXTURE_OWNER_LIMIT = 10,    /* FAILED before 0.2.0-dev.33.42: the owner held 16 live textures. Not given since 0.2.0-dev.33.42 */
    KILN_RENDER_TEXTURE_TOTAL_LIMIT = 11,    /* FAILED before 0.2.0-dev.33.42: 64 live textures existed. Not given since 0.2.0-dev.33.42 */
    KILN_RENDER_TEXTURE_MEMORY_LIMIT = 12,   /* refusal (a picture a mod set, 0.2.0-dev.33.42): the computer has no memory left for
                                                it. Before 0.2.0-dev.33.42: over 128 MiB for the owner or 512 MiB in all */
    KILN_RENDER_TEXTURE_PICTURE_CHANGED = 13,/* WAITING: the swapchain's format or colour space changed since the capture */
    KILN_RENDER_TEXTURE_IMAGE_LIMIT = 14,    /* FAILED: kiln.ui's 960 overlay images exist */
    KILN_RENDER_TEXTURE_NO_WORLD_SOURCE = 15,/* refusal (WORLD): no picture of the world before the HUD here: the sigdb feature
                                                render.capture_world is off, the tap is off, or the game's anti-aliasing has no
                                                upscaler pass (detail says which). Since 0.2.0-dev.33.3 */
    KILN_RENDER_TEXTURE_PHOTO_BUSY = 16,    /* 1.0: a photo holds this texture */
};
/* KilnRenderCapture.flags */
enum {
    KILN_RENDER_CAPTURE_REPEAT = 1u,   /* capture again every interval_ms until STOP, release or the end */
    KILN_RENDER_CAPTURE_READBACK = 2u, /* also copy the pixels back for texture_read (8-bit sRGB RGBA) */
    KILN_RENDER_CAPTURE_STOP = 4u,     /* cancel the waiting or repeating capture (nothing else in the request is read) */
    KILN_RENDER_CAPTURE_WORLD = 8u,    /* the world before the HUD instead of the presented picture (see "World captures";
                                          x0..y1 are then in 0..1 of the game's render size). Since 0.2.0-dev.33.3 */
};
/* KilnRenderTextureInfo.flags */
enum {
    KILN_RENDER_TEXTURE_PENDING = 1u,   /* a capture, or a picture a mod set (0.2.0-dev.33.42), waits for an overlay frame */
    KILN_RENDER_TEXTURE_REPEATING = 2u, /* a repeating capture is on */
    KILN_RENDER_TEXTURE_COVERED = 4u,   /* Kiln's screen pass (effects, backdrop) drew over the last captured frame */
    KILN_RENDER_TEXTURE_PIXELS = 8u,    /* texture_read has pixels: the last capture's (READBACK), or since 0.2.0-dev.33.42 those of a
                                           picture a mod set (KILN_RENDER_TEXTURE_SET_READBACK) once it shows */
    KILN_RENDER_TEXTURE_WORLD_CAPTURE = 16u, /* the picture the texture holds comes from a world capture (WORLD): no HUD or
                                           overlay in it. A waiting capture changes it only when it completes (an earlier
                                           presented picture still held keeps it off). Since 0.2.0-dev.33.3 */
};

typedef struct KilnRenderCapture {
    uint32_t size;        /* set to sizeof(KilnRenderCapture) */
    uint32_t flags;       /* KILN_RENDER_CAPTURE_* */
    float x0, y0, x1, y1; /* the source rectangle in 0..1 of the presented picture (top left 0,0); all 0 = the whole
                             picture. Stretched over the whole texture */
    uint32_t interval_ms; /* REPEAT: at least this long between captures (16..3600000) */
    uint32_t reserved;    /* 0 */
} KilnRenderCapture;      /* 32 bytes */

typedef struct KilnRenderTextureInfo {
    uint32_t size;        /* set to sizeof(KilnRenderTextureInfo) before calling */
    uint32_t state;       /* KILN_RENDER_TEXTURE_WAITING .. _UNAVAILABLE */
    uint32_t reason;      /* KILN_RENDER_TEXTURE_* reason */
    uint32_t width, height;
    uint32_t format;      /* VkFormat of the pixels (the swapchain's at the last capture); 0 before the first */
    uint32_t flags;       /* KILN_RENDER_TEXTURE_PENDING / _REPEATING / _COVERED / _PIXELS */
    uint32_t refusal;     /* why the last texture_capture, texture_set_pixels or texture_set_png was refused (0: accepted) */
    uint64_t captures;    /* captures completed into it (a picture a mod set is none) */
    uint64_t frame;       /* the overlay frame (kiln.ui present count) of the last completed capture or set picture */
    char detail[128];     /* why, in words, NUL-terminated; "" when nothing is wrong */
} KilnRenderTextureInfo;  /* 176 bytes */

typedef struct KilnRenderTextureStatus {
    uint32_t size;        /* set to sizeof(KilnRenderTextureStatus) before calling */
    uint32_t available;   /* 1: textures and captures work now; 0: detail says why (pending until the overlay draws) */
    uint32_t live;        /* live textures, all owners */
    uint32_t pending;     /* captures, and pictures mods set (0.2.0-dev.33.42), that wait for an overlay frame */
    uint64_t bytes;       /* memory the live textures hold: on the GPU, for read-back, pictures on their way */
    uint64_t captures;    /* captures recorded since start */
    uint64_t deferred;    /* frames in which a waiting capture was put off by the budget */
    char detail[128];
} KilnRenderTextureStatus; /* 168 bytes */

/* ---- pixel upload (0.2.0-dev.33.42, issue #440) ----
 * A mod puts its own picture on a texture (texture_set_pixels, texture_set_png at the end of the table). The capability
 * row ui.render_texture_upload says whether that works.
 * Showing: the picture is copied to the graphics card in the overlay's next frames and shows once all of it is there. The
 * picture before it stays until then. A texture shows the newest request: a set ends a waiting or repeating capture, and a
 * later capture replaces the set picture.
 * Colour: 8-bit sRGB with straight alpha, on an SDR and an HDR screen alike. Its alpha counts when it is drawn; a capture
 * is always opaque. A switch between SDR and HDR keeps the picture.
 * Mipmaps are made on the caller's thread, in linear light and weighted by alpha, so a far picture is neither too dark nor
 * dark at its cut-out edges. The image calls and scene surfaces read them.
 * Memory: 4 bytes a pixel on the graphics card, a third more with mipmaps, and the same again from the second picture on
 * (the old one shows while the new one is copied). The computer's copy goes once the graphics card has the picture, unless
 * KILN_RENDER_TEXTURE_SET_READBACK keeps it for texture_read. A picture there is no memory for is refused (GPU_MEMORY,
 * MEMORY_LIMIT) and the old one stays.
 * The end: as for every texture (Lifetime above). When the world or the graphics device changes, make the texture again and
 * set its picture again.
 * Threads: any. The copy, the PNG and the mipmaps are worked on in the call, without holding up a frame: use a worker for
 * big pictures. */
/* flags of texture_set_pixels and texture_set_png */
enum {
    KILN_RENDER_TEXTURE_SET_MIPMAPS = 1u,  /* make the mip chain (linear light, weighted by alpha) */
    KILN_RENDER_TEXTURE_SET_READBACK = 2u, /* keep the pixels for texture_read (RenderTexture.ReadPixels) */
};
/* KilnRenderTextureReads.content: what the texture shows now */
enum {
    KILN_RENDER_TEXTURE_CONTENT_EMPTY = 0,  /* no picture yet (or it ended) */
    KILN_RENDER_TEXTURE_CONTENT_PICTURE = 1, /* a capture of the presented picture */
    KILN_RENDER_TEXTURE_CONTENT_WORLD = 2,   /* a world capture (KILN_RENDER_CAPTURE_WORLD) */
    KILN_RENDER_TEXTURE_CONTENT_PIXELS = 3,  /* pixels a mod set (texture_set_pixels / texture_set_png) */
};

typedef struct KilnRenderTextureReads {
    uint32_t size;         /* set to sizeof(KilnRenderTextureReads) before calling */
    uint32_t content;      /* KILN_RENDER_TEXTURE_CONTENT_* */
    uint32_t mip_levels;   /* 0 while it holds nothing, 1 without mipmaps */
    uint32_t reserved;     /* 0 */
    uint64_t memory_bytes; /* what this texture holds: on the GPU, for read-back, and a picture on its way */
} KilnRenderTextureReads; /* 24 bytes */

/* ---- world faces (v7, since 0.2.0-dev.32.16) ----
 * A face batch is a set of flat four-sided faces in the world (voxel sides, building previews, area marks), each a
 * parallelogram with its own colour and alpha, drawn translucent by Kiln's overlay at every overlay frame while the batch
 * lives. Unlike the drawing calls above, the faces can be tested against the game's scene depth: a face behind terrain, a
 * wall or a character is hidden (or dimmed: occluded_alpha), one in front is drawn over the picture.
 * Depth: the game's scene depth is read where its upscaler pass reads it (FSR 3, DLSS/DLAA or the game's third upscaler
 * kind: sigdb feature ui.world_faces.depth, docs/kiln/render.md "World faces"). The first batch that asks for depth
 * installs, on demand, Kiln's links on that pass (PassRecord and the render command executor): after the game's pass,
 * kiln.render declares the depth texture with the use the game's FSR 3 branch gives it, flushes the barriers and writes a
 * command of its own into the pass's command stream; when the game executes it, the depth is copied into a Kiln image.
 * Nothing is installed for a player whose mods never ask. With anti-aliasing that does not upscale (no upscaler pass), on
 * a build whose feature is off, or before the first frame there is no depth: depth_mode decides (TESTED: not drawn;
 * TESTED_OR_PLAIN: drawn untested; PLAIN: never tested). faces_status says whether this frame had depth and why not.
 * Drawing: in Kiln's overlay render pass, before ImGui's draw lists (under every kiln.render drawing and Kiln window),
 * colours as the overlay writes them (like the drawing calls' colours), alpha blended, no depth written: faces of
 * one batch are drawn in their order, batches in the frame plan's order (below).
 * Budget per overlay frame: 131,072 faces in all. Batches are taken by priority (higher first), then the older first; a
 * batch the budget cuts draws its first faces only (why_not BUDGET). The highest priority is drawn last (on top). A batch
 * whose bounds are outside the view or behind the camera is skipped whole (OUT_OF_VIEW).
 * Limits: 131,072 faces in a batch; 64 live batches and 262,144 faces per owner; 512 batches and 524,288 faces in all.
 * Lifetime: owner-scoped like render textures. faces_release ends one, faces_clear ends an owner's and forgets them, the
 * owner's retirement ends all of its; a batch also ends when the client world it was made in stops or another starts
 * (one made with no world takes the next). Ended handles answer faces_info (ENDED) until the owner's faces_clear.
 * Threads: every face function on any thread.
 * Rings (since 0.2.0-dev.33.27, mod API 0.2.73): with KILN_RENDER_FACES_RINGS the batch's records are KilnRenderRing, of the
 * same size, and faces_create and faces_set take them in place of faces. A ring marks where a ball around a point meets what
 * the game drew: Kiln's overlay reads the scene depth under each pixel and colours the line on the ball's surface, so it lies
 * on ground, slopes, walls and every bump (and over characters and props inside the ball); the sky takes none. Rings need the
 * depth: depth_mode is TESTED, and a frame without depth draws none (why_not NO_DEPTH). Their shaders and pipeline are their
 * own: on a device that cannot make them only rings are missing (why_not GPU), and faces go on. While a live ring batch lacks
 * either, faces_info's detail says so. Everything above holds for rings too, one counting as a face. A batch keeps its kind:
 * faces_options with the other one is refused. An older Kiln refuses the flag (KILN_ERR_INVALID_ARGUMENT). */
/* KilnRenderFaceBatch.flags */
enum {
    KILN_RENDER_FACES_HIDDEN = 1u,    /* kept but not drawn */
    KILN_RENDER_FACES_CULL_BACK = 2u, /* a face is drawn only from its front: the side cross(edge_u, edge_v) points to */
    KILN_RENDER_FACES_RINGS = 4u,     /* since 0.2.0-dev.33.27: the records are KilnRenderRing (not with CULL_BACK) */
};
/* KilnRenderFaceBatch.depth_mode */
enum {
    KILN_RENDER_DEPTH_TESTED = 0,         /* tested against the scene depth; not drawn in a frame without depth */
    KILN_RENDER_DEPTH_TESTED_OR_PLAIN = 1,/* tested when the frame has depth, else drawn untested */
    KILN_RENDER_DEPTH_PLAIN = 2,          /* never tested: drawn over the picture like the drawing calls */
};
/* KilnRenderFaceInfo.state */
enum {
    KILN_RENDER_FACES_LIVE = 0,        /* drawn at each overlay frame (why_not says what the last one did) */
    KILN_RENDER_FACES_ENDED = 1,       /* terminal: released, its owner retired, the world changed */
    KILN_RENDER_FACES_FAILED = 2,      /* terminal: refused at creation (a limit) */
    KILN_RENDER_FACES_UNAVAILABLE = 3, /* no world faces here (a server, the overlay off): detail says why */
};
/* KilnRenderFaceInfo.reason and .refusal */
enum {
    KILN_RENDER_FACES_OK = 0,
    KILN_RENDER_FACES_NO_BACKEND = 1,  /* a dedicated server or a process without Kiln's overlay */
    KILN_RENDER_FACES_OVERLAY_OFF = 2, /* Kiln's overlay does not draw with Vulkan in this session */
    KILN_RENDER_FACES_RELEASED = 3,    /* ENDED: faces_release or faces_clear */
    KILN_RENDER_FACES_OWNER = 4,       /* ENDED: the owner retired (its mod unloaded) */
    KILN_RENDER_FACES_WORLD = 5,       /* ENDED: the client world it was made in stopped, or another started */
    KILN_RENDER_FACES_OWNER_LIMIT = 6, /* FAILED: the owner holds 64 live batches already */
    KILN_RENDER_FACES_TOTAL_LIMIT = 7, /* FAILED: 512 live batches exist */
    KILN_RENDER_FACES_FACE_LIMIT = 8,  /* FAILED (or faces_set's refusal): over 262,144 faces for the owner or 524,288 in all */
};
/* KilnRenderFaceInfo.why_not: what the last overlay frame did with the batch */
enum {
    KILN_RENDER_FACES_SHOWN_ALL = 0,         /* every face went to the GPU (back faces CULL_BACK drops count as drawn) */
    KILN_RENDER_FACES_SHOWN_WAITING = 1,     /* no overlay frame since it was made */
    KILN_RENDER_FACES_SHOWN_HIDDEN = 2,      /* the HIDDEN flag */
    KILN_RENDER_FACES_SHOWN_EMPTY = 3,       /* no faces */
    KILN_RENDER_FACES_SHOWN_OUT_OF_VIEW = 4, /* its bounds are outside the view */
    KILN_RENDER_FACES_SHOWN_BUDGET = 5,      /* the frame's face budget cut some or all of it */
    KILN_RENDER_FACES_SHOWN_NO_DEPTH = 6,    /* TESTED and the frame had no scene depth */
    KILN_RENDER_FACES_SHOWN_NO_CAMERA = 7,   /* no camera this frame (feature render.camera, a menu) */
    KILN_RENDER_FACES_SHOWN_ENDED = 8,       /* not live */
    KILN_RENDER_FACES_SHOWN_GPU = 9,         /* its GPU buffer could not be made (memory); tried again. Rings: or their pipeline */
};

typedef struct KilnRenderFace {
    float corner[3]; /* metres, relative to the batch's origin */
    float edge_u[3]; /* the face is corner + a * edge_u + b * edge_v for a, b in 0..1 (metres) */
    float edge_v[3];
    uint32_t rgba;   /* 0xRRGGBBAA */
} KilnRenderFace;    /* 40 bytes; every value finite, each coordinate within 65,536 m of the origin */

/* A record of a batch with KILN_RENDER_FACES_RINGS (since 0.2.0-dev.33.27): pass the array as KilnRenderFace records. */
typedef struct KilnRenderRing {
    float center[3];      /* the ball's centre: metres, relative to the batch's origin (within 65,536 m) */
    float radius;         /* the ball's radius in metres: above 0, up to 65,536 */
    float width;          /* the line's width in pixels of the overlay, 0..256 (0: no line) */
    float fill;           /* 0..1: the share of the alpha given to the surface inside the ball (0: only the line) */
    uint32_t reserved[3]; /* 0 */
    uint32_t rgba;        /* 0xRRGGBBAA */
} KilnRenderRing;         /* 40 bytes; every value finite */

typedef struct KilnRenderFaceBatch {
    uint32_t size;           /* sizeof(KilnRenderFaceBatch) */
    uint32_t flags;          /* KILN_RENDER_FACES_HIDDEN / _CULL_BACK / _RINGS */
    double origin[3];        /* world metres; the faces are relative to it (finite, within 1e9 m) */
    uint32_t depth_mode;     /* KILN_RENDER_DEPTH_* (rings: TESTED) */
    float occluded_alpha;    /* 0..1: the share of a face's alpha kept where the scene covers it (0: hidden; rings: 0) */
    float depth_bias;        /* 0..1000 m a face may lie behind the scene and still count as in front (rings: 0) */
    float depth_bias_rel;    /* 0..1: plus this share of the face's distance (0.002: 2 mm per metre; rings: 0) */
    int32_t priority;        /* the frame budget's order: higher first; also drawn later (on top) */
    uint32_t reserved[3];    /* 0 */
} KilnRenderFaceBatch;       /* 64 bytes */

typedef struct KilnRenderFaceInfo {
    uint32_t size;        /* set to sizeof(KilnRenderFaceInfo) before calling */
    uint32_t state;       /* KILN_RENDER_FACES_LIVE .. _UNAVAILABLE */
    uint32_t reason;      /* KILN_RENDER_FACES_* reason (0 while live) */
    uint32_t refusal;     /* the last faces_set's refusal (FACE_LIMIT), 0 after one that was taken */
    uint32_t faces;       /* faces in the batch (0 once ended) */
    uint32_t drawn;       /* faces drawn in the last overlay frame */
    uint32_t why_not;     /* KILN_RENDER_FACES_SHOWN_*: why fewer than all */
    uint32_t tested;      /* 1: the last frame's faces were tested against the scene depth */
    uint32_t version;     /* faces_set and faces_options calls taken */
    uint32_t reserved;
    uint64_t frame;       /* the overlay frame (kiln.ui present count) that last drew some of it; 0: none yet */
    char detail[128];     /* why, in words, NUL-terminated; "" when nothing is wrong */
} KilnRenderFaceInfo;     /* 176 bytes */

typedef struct KilnRenderFacesStatus {
    uint32_t size;          /* set to sizeof(KilnRenderFacesStatus) before calling */
    uint32_t available;     /* 1: batches draw (the overlay draws with Vulkan); 0: detail says why */
    uint32_t depth;         /* 1: the depth tap works on this build (feature ui.world_faces.depth, its checks) */
    uint32_t depth_live;    /* 1: the last overlay frame had that frame's scene depth */
    uint32_t batches;       /* live batches, all owners */
    uint32_t faces;         /* faces in them */
    uint32_t drawn;         /* faces drawn in the last overlay frame */
    uint32_t budget;        /* faces per overlay frame (131,072) */
    uint32_t depth_width, depth_height; /* the last depth copy's size (the game's render size) */
    uint64_t depth_frames;  /* depth copies made */
    uint64_t frames;        /* overlay frames that drew faces */
    char detail[128];       /* why batches do not draw; "" when they do */
    char depth_detail[128]; /* why the last frame had no depth (or the tap is off); "" when it had */
} KilnRenderFacesStatus;    /* 312 bytes */

/* ---- the GPU frame clock (v8, since 0.2.0-dev.32.17) ----
 * The game's own frame counters on its graphics device, read (never written) wherever this is called: which frame the
 * game's renderer builds now, which it handed to the GPU last, and up to which one the GPU has finished. A mod that
 * draws through the game's own UI images (a native widget image it fills itself) stamps each image with `next` in every
 * frame that draws it, and may overwrite or reuse it once `completed` has reached that stamp: every GPU command of the
 * frame the stamp names has finished then. These are the numbers the game's own fence wait keeps (BeginFrame waits
 * for a frame slot's last frame before it reuses that slot), not a guess such as frames_in_flight + 2.
 *  - next: the frame the game's renderer builds now; work queued for the GPU now (a draw, an image upload) belongs to
 *    it. submitted: the last frame handed to the GPU (next - 1 once a frame was submitted). completed: every frame up
 *    to and including this one has finished on the GPU. completed <= submitted <= next; all three only grow.
 *  - frames_in_flight: how many frames the GPU may work on at once (the game's frame slots; 2 on the builds measured).
 *  - When a replaced image shows: an upload through the game's own image upload lands in the frame being built (`next`
 *    at the time) and the game orders it after every earlier frame's GPU work, so a draw recorded in an earlier frame
 *    never sees the new pixels, but every draw recorded in the frame the upload lands in and in every later frame does.
 *    Replace an image only when no draw with its old meaning is recorded in that frame or later (stamp every frame that
 *    draws it). That upload discards the image's old contents first: upload whole images. Kiln never calls it; see
 *    docs/kiln/render.md "GPU frame clock" for what it does when the game runs out of upload memory.
 *  - available 0: no numbers (all zero) and detail says why: the sigdb feature render.gpu_frames off on this build,
 *    the character preview's frame link (the way Kiln finds the game's graphics device) not in, no frame recorded yet,
 *    or the device not as Kiln measured it (then the feature is lowered for the session). A dedicated server has no
 *    kiln.render at all (the service lookup gives NULL; the row render.gpu_frames says wrong-side there). Any thread;
 *    cheap and lock-free (a few reads of the game's memory, no lock of Kiln's or the game's). next is 0 while not
 *    available: stamp only with an available clock (the game's first frame is 1, so completed 0 means none finished).
 */
typedef struct KilnRenderGpuFrames {
    uint32_t size;             /* set to sizeof(KilnRenderGpuFrames) before calling */
    uint32_t available;        /* 1: the numbers below are the game's own; 0: detail says why (the numbers are 0) */
    uint64_t next;             /* the frame the game's renderer builds now (stamp each use of an image with it) */
    uint64_t submitted;        /* the last frame handed to the GPU */
    uint64_t completed;        /* every frame up to this one has finished on the GPU */
    uint32_t frames_in_flight; /* frames the GPU may work on at once */
    uint32_t reserved;         /* 0 */
    char detail[128];          /* why, in words, NUL-terminated; "" when available */
} KilnRenderGpuFrames;         /* 168 bytes */

/* ---- scene surfaces (0.2.0-dev.33.3; render.surface_pass, render.surface_depth) ----
 * A render texture's picture on a flat four-cornered surface in the world, drawn by Kiln's overlay under its other drawing
 * and, by depth_mode, tested against the scene depth world faces read (ui.world_faces.depth): a part behind terrain, a
 * wall or a character is not drawn. The surface is center +/- right * width/2 +/- up * height/2; the texture's top left
 * is at center - right * width/2 + up * height/2. Texture coordinates: q * uv.xy + uv.zw, q 0..1 from that corner
 * (clamped to the texture's edge outside 0..1). A surface's placement and pass never change: surface_create again with
 * `replaces` (the old one ends in the same step, no frame shows both or neither). Captures never include the overlay's
 * drawing, so a surface showing a capture cannot feed back into it. Threads: any. */
/* KilnRenderSurface.flags */
enum {
    KILN_RENDER_SURFACE_HIDDEN = 1u, /* kept but not drawn */
    KILN_RENDER_SURFACE_LIGHT = 2u,  /* KilnRenderLitSurface, since 1.0 */
};
/* KilnRenderSurfaceInfo.state */
enum {
    KILN_RENDER_SURFACE_LIVE = 0,        /* drawn at each overlay frame (why_not says what the last one did) */
    KILN_RENDER_SURFACE_ENDED = 1,       /* terminal: released, replaced, its owner retired, the world changed */
    KILN_RENDER_SURFACE_UNAVAILABLE = 3, /* no scene surfaces here (a server, the overlay off): detail says why */
};
/* KilnRenderSurfaceInfo.reason */
enum {
    KILN_RENDER_SURFACE_OK = 0,
    KILN_RENDER_SURFACE_NO_BACKEND = 1,  /* a dedicated server or a process without Kiln's overlay */
    KILN_RENDER_SURFACE_OVERLAY_OFF = 2, /* Kiln's overlay does not draw with Vulkan in this session */
    KILN_RENDER_SURFACE_RELEASED = 3,    /* ENDED: surface_release or surface_clear */
    KILN_RENDER_SURFACE_OWNER = 4,       /* ENDED: the owner retired (its mod unloaded) */
    KILN_RENDER_SURFACE_WORLD = 5,       /* ENDED: the client world it was made in stopped, or another started */
    KILN_RENDER_SURFACE_REPLACED = 6,    /* ENDED: a surface_create with `replaces` took its place */
};
/* KilnRenderSurfaceInfo.why_not: what the last overlay frame did with it */
enum {
    KILN_RENDER_SURFACE_SHOWN = 0,         /* drawn */
    KILN_RENDER_SURFACE_SHOWN_WAITING = 1, /* no overlay frame since it was made */
    KILN_RENDER_SURFACE_SHOWN_HIDDEN = 2,  /* the HIDDEN flag */
    KILN_RENDER_SURFACE_SHOWN_NO_TEXTURE = 3, /* its render texture has no picture (not READY, ended, unknown) */
    KILN_RENDER_SURFACE_SHOWN_OUT_OF_VIEW = 4, /* behind the camera, or a projection that is not finite */
    KILN_RENDER_SURFACE_SHOWN_NO_DEPTH = 5,   /* TESTED and the frame had no scene depth: omitted */
    KILN_RENDER_SURFACE_SHOWN_NO_CAMERA = 6,  /* no camera this frame (feature render.camera, a menu) */
    KILN_RENDER_SURFACE_SHOWN_ENDED = 7,      /* not live */
    KILN_RENDER_SURFACE_SHOWN_GPU = 8,        /* the surfaces' pipeline could not be made on this device */
};

typedef struct KilnRenderSurface {
    uint32_t size;          /* sizeof(KilnRenderSurface) */
    uint32_t flags;         /* KILN_RENDER_SURFACE_HIDDEN, KILN_RENDER_SURFACE_LIGHT */
    double center[3];       /* world metres (finite, within 1e9 m) */
    float right[3];         /* the texture's +x direction in the world (normalized by Kiln; not 0, not parallel to up) */
    float up[3];            /* the texture's -y direction (its top) in the world (normalized by Kiln) */
    float width, height;    /* metres, > 0 and <= 65,536 */
    KilnHandle texture;     /* a render texture (texture_create's handle) */
    float tint[4];          /* RGBA multiplier of each texel, 0..1 (1, 1, 1, 1: as captured) */
    float uv[4];            /* texture coordinates: scale x, y and offset x, y (finite) */
    uint32_t depth_mode;    /* KILN_RENDER_DEPTH_* (as world faces): TESTED is omitted in a frame without depth */
    float depth_bias;       /* 0..1000 m a part may lie behind the scene and still count as in front */
    float depth_bias_rel;   /* 0..1: plus this share of its distance */
    int32_t priority;       /* drawn in order of priority (higher later: on top), then of creation */
    KilnHandle replaces;    /* 0, or a live surface of the same owner that ends as this one starts (REPLACED) */
} KilnRenderSurface;        /* 128 bytes */

/* 1.0. Pass &base with LIGHT and base.size = sizeof(KilnRenderLitSurface). A full-view world
 * capture with read-back supplies an estimated brightness, shared by any number of surfaces. base.tint's colours may be
 * 0..16 here: the estimate times the tint, at most 1, multiplies each texel (dark wood in full light reads about 0.45, so
 * 2.2 shows a white picture on it white). A surface that `replaces` one with the same light goes on with its estimate. */
typedef struct KilnRenderLitSurface {
    KilnRenderSurface base;
    KilnHandle light;
} KilnRenderLitSurface;

/* 1.0. A one-shot reading across a surface's projected rectangle. Only HIT has geometry. */
enum {
    KILN_RENDER_PROBE_PENDING = 0, KILN_RENDER_PROBE_HIT = 1,
    KILN_RENDER_PROBE_MISS = 2, KILN_RENDER_PROBE_UNKNOWN = 3
};
typedef struct KilnRenderProbe {
    uint32_t size, state;
    uint64_t frame;       /* present count when sampled */
    double position[3];   /* centre ray on the fitted plane, world metres */
    float normal[3];      /* unit normal toward the viewer */
    float distance;       /* from the camera, metres */
    float protrusion;     /* greatest height toward the viewer along the normal */
    float bias;           /* greatest camera-space depth deficit of the requested rectangle */
    char detail[104];     /* UNKNOWN reason, NUL terminated */
} KilnRenderProbe;

typedef struct KilnRenderSurfaceInfo {
    uint32_t size;          /* set to sizeof(KilnRenderSurfaceInfo) before calling */
    uint32_t state;         /* KILN_RENDER_SURFACE_LIVE .. _UNAVAILABLE */
    uint32_t reason;        /* KILN_RENDER_SURFACE_* reason (0 while live) */
    uint32_t why_not;       /* KILN_RENDER_SURFACE_SHOWN_* */
    uint32_t tested;        /* 1: the last frame tested it against the scene depth */
    uint32_t reserved;      /* brightness since 1.0: 0 no estimate, 1..256 multiplier (value - 1) / 255 */
    uint64_t frame;         /* the overlay frame (kiln.ui present count) that last drew it; 0: none yet */
    char detail[128];       /* why, in words, NUL-terminated; "" when nothing is wrong */
} KilnRenderSurfaceInfo;    /* 160 bytes */

typedef struct KilnRenderSurfaceStatus {
    uint32_t size;          /* set to sizeof(KilnRenderSurfaceStatus) before calling */
    uint32_t available;     /* 1: surfaces draw here (a game client with Kiln's overlay drawing with Vulkan) */
    uint32_t live;          /* live surfaces, all owners */
    uint32_t drawn;         /* surfaces drawn in the last overlay frame */
    uint32_t depth;         /* 1: the last overlay frame had the scene depth */
    uint32_t reserved;
    uint64_t frames;        /* overlay frames that drew surfaces */
    char detail[128];       /* why surfaces (or their depth) are off; "" when nothing is */
} KilnRenderSurfaceStatus;  /* 160 bytes */

/* ---- held-weapon mesh glow (0.2.0-dev.33.10, issue #325; ui.mesh_glow) ----
 * Per-entity emissive glow rendered directly on the entity's held weapon mesh(es) (HandR / HandL visual attachments,
 * including both blades of dual-wield daggers) in the game's Model_GBuffer_*GpuCulling2* fragment shaders via 23 unused
 * bits of RenderInstanceData. Client presentation only: writes no game ECS components and leaves vanilla clients and
 * saves untouched. Threads: any. */
enum {
    KILN_RENDER_GLOW_FLAG_NONE = 0u,
};

typedef struct KilnRenderGlow {
    uint32_t size;          /* sizeof(KilnRenderGlow) = 32 */
    KilnEntity entity;      /* owning character entity (player or NPC); must be nonzero */
    uint32_t rgb;           /* 0x00RRGGBB sRGB tint colour (top byte must be 0) */
    float intensity;        /* finite > 0 HDR radiance scale (1.0 standard; up to 16.0 in the shader) */
    float pulse_speed;      /* finite >= 0 cycles per second (0 = steady) */
    float pulse_min_factor; /* finite in [0, 1] minimum intensity fraction at pulse trough */
    uint32_t flags;         /* KILN_RENDER_GLOW_FLAG_* (must be 0) */
    uint32_t reserved;      /* 0 */
} KilnRenderGlow;           /* 32 bytes */

typedef struct KilnRenderGlowStatus {
    uint32_t size;            /* set to sizeof(KilnRenderGlowStatus) before calling */
    uint8_t available;        /* 1: mesh glow is available on this client; 0: detail says why */
    uint8_t shader_on;        /* 1: Vulkan Model_GBuffer shader patcher is enabled */
    uint8_t tap_installed;    /* 1: RenderInstanceData upload tap is installed */
    uint8_t staged;           /* 1: client ECS stages are active */
    uint32_t shaders_patched; /* Model_GBuffer fragment shader pipelines patched so far */
    uint32_t targets;         /* distinct owning entities with a live glow */
    uint32_t applied;         /* weapon render instances currently glowing */
    uint32_t reserved;
    uint64_t uploads;         /* RenderInstanceData uploads injected by the tap */
    uint64_t marks;           /* renderer MarkDirty calls made by Kiln */
    char detail[152];         /* why mesh glow is off or faulted, NUL-terminated; "" when ready */
} KilnRenderGlowStatus;       /* 192 bytes */

/* ---- whole-character overlays (1.0; ui.model_overlay) ----
 * A mod's own images over everything one character wears and holds: blood, mud, ash, snow. Each layer is projected onto
 * the character's bind pose, so it runs across body and armour and moves with them; attached items carry it too. Drawn by
 * Kiln's block in the game's model G-buffer shaders, which is put there only when an installed mod uses overlays (decided
 * when the game makes those shaders). Client presentation only: writes no game ECS components. Threads: any. */
enum {
    KILN_RENDER_OVERLAY_FADE = 1u, /* the image fades in evenly; without it the image's alpha is the order it fills in */
};

typedef struct KilnRenderOverlayLayer {
    uint32_t size;       /* sizeof(KilnRenderOverlayLayer) = 64 */
    uint32_t flags;      /* KILN_RENDER_OVERLAY_* */
    uint64_t image;      /* overlay_image_create's handle; 0: the plain colour (no image: it fades in evenly) */
    uint32_t rgb;        /* 0x00RRGGBB sRGB tint over the image (top byte must be 0) */
    float opacity;       /* 0..1: the most the layer ever hides */
    float cover;         /* 0..1: 0 stains what is under it, 1 paints over it */
    float roughness;     /* 0 mirror .. 1 matt; below 0: the surface keeps its own */
    float tile;          /* metres one image covers, above 0 */
    float softness;      /* 0..1: how wide the edge of a spreading image is */
    float from, to;      /* strength 0..1, going from one to the other over fade_ms from start_ms */
    uint64_t start_ms;   /* on GetTickCount64's clock */
    uint32_t fade_ms;    /* 0: `to` at once */
    uint32_t reserved;   /* 0 */
} KilnRenderOverlayLayer; /* 64 bytes */

typedef struct KilnRenderOverlayStatus {
    uint32_t size;          /* set to sizeof(KilnRenderOverlayStatus) before calling */
    uint8_t available;      /* 1: overlays draw on this client; 0: detail says why */
    uint8_t shader_on;      /* 1: the overlay block is in the game's G-buffer shaders (or goes in when they are made) */
    uint8_t tap_installed;  /* 1: RenderInstanceData upload tap is installed */
    uint8_t staged;         /* 1: client ECS stages are active */
    uint32_t characters;    /* entities with layers */
    uint32_t applied;       /* render instances drawn with them */
    uint32_t images;        /* distinct images held */
    uint32_t pages;         /* table pages (256 characters each) */
    uint64_t uploads;       /* RenderInstanceData uploads written by the tap */
    uint32_t reason;        /* KILN_CAP_REASON_*: NONE when available, POLICY when nothing is wrong (no mod uses overlays,
                             * switched off, or a restart is needed), WRONG_SIDE, else FAULTED */
    char detail[156];       /* why overlays are off or faulted, NUL-terminated; "" when ready */
} KilnRenderOverlayStatus;  /* 192 bytes */

/* ---- colours and glow of one entity's own model (0.2.0-dev.33.28; model_colors_* at the end of the table) ----
 * The game's shader multiplies every drawn instance's colour by a tint and its materials' emissive by a factor; the
 * game leaves both white on creatures. glow and tint multiply them: 1 is as the game draws it, less dims (a material
 * can not get brighter than it is, and one with no emissive never glows). Only an entity's own model (creatures and
 * objects): not the body of a player or a villager, and not what is attached to one. */
typedef struct KilnRenderModelColors {
    uint32_t size;           /* sizeof(KilnRenderModelColors) */
    KilnEntity entity;       /* the client world's */
    float glow[3];           /* 0..1 */
    float tint[3];           /* 0..1 */
    uint32_t fade_ms;        /* from what is shown to these */
    int32_t priority;        /* between owners: higher wins, then the later call */
    float pulse_low;         /* with pulse_ms: the share of glow at the bottom of a beat, 0..1 */
    uint32_t pulse_ms;       /* 0: steady; else one beat, 50..65535 */
    uint32_t pulse_phase_ms; /* how far into its beat the call is (below pulse_ms) */
    uint32_t flags;          /* 0, or 1 for KilnRenderModelDyes (since 1.0) */
} KilnRenderModelColors;

/* Optional tail. Pass &colors with size = sizeof(KilnRenderModelDyes), flags = 1. The three low
 * bytes of each colour are RGB. The renderer owns the upper byte of the instance word. */
typedef struct KilnRenderModelDyes {
    KilnRenderModelColors colors;
    uint32_t dyes[3];
} KilnRenderModelDyes;

typedef struct KilnRenderModelColorsStatus {
    uint32_t size;
    uint8_t available, tap_installed, staged, reserved;
    uint32_t targets; /* entities with colours set */
    uint32_t applied; /* instances drawn with them */
    uint64_t uploads; /* instances packed with them since the start */
    uint64_t marks;   /* instances asked to be packed again since the start */
    char detail[160]; /* why they are off; empty while available */
} KilnRenderModelColorsStatus;

/* Places in a primary world frame (1.0). These bits describe recording opportunities.
 * They do not grant access to the game's command list. */
#define KILN_RENDER_BEFORE_WATER   1u
#define KILN_RENDER_BEFORE_EFFECTS 2u
#define KILN_RENDER_BEFORE_GLOW    4u
#define KILN_RENDER_BEFORE_AA      8u
#define KILN_RENDER_AFTER_SCENE   16u

#define KILN_RENDER_STAGES_READY       0u
#define KILN_RENDER_STAGES_NO_FRAME    1u
#define KILN_RENDER_STAGES_UNSUPPORTED 2u
#define KILN_RENDER_STAGES_MISSING     3u
#define KILN_RENDER_STAGES_DEVICE      4u
#define KILN_RENDER_STAGES_LAYOUT      5u

typedef struct KilnRenderStages {
    uint32_t size;         /* sizeof(KilnRenderStages) */
    uint32_t requested;    /* the bits passed to stages_watch */
    uint32_t supported;    /* requested places with working links on this build */
    uint32_t available;    /* supported places seen in this primary frame */
    uint32_t reason;       /* KILN_RENDER_STAGES_* */
    uint32_t session;      /* client world number, zero without a frame */
    uint64_t frame;        /* gpu_frames.next when recording, zero without a frame */
    char detail[128];      /* first missing prerequisite */
} KilnRenderStages;

/* 1.0. Right-handed or left-handed conventions follow the game's world coordinates.
 * Position is in local metres, UV starts at top left, RGBA is straight linear colour. */
typedef struct KilnRenderMeshVertex {
    float position[3], uv[2], tint[4];
} KilnRenderMeshVertex;
#define KILN_MESH_DEPTH_OFF   0u
#define KILN_MESH_DEPTH_TEST  1u
#define KILN_MESH_DEPTH_WRITE 2u
typedef struct KilnRenderMesh {
    uint32_t size, stage;       /* one stage, or zero for earliest compatible pre-AA placement */
    int32_t priority;          /* smaller first, then creation order */
    uint32_t png;              /* 0 for tightly packed RGBA8 sRGB or white, 1 for PNG */
    float transform[16];       /* row vector, translation in elements 12 through 14 */
    const KilnRenderMeshVertex* vertices;
    const uint32_t* indices;
    uint32_t vertex_count, index_count;
    const uint8_t* picture;    /* null with zero dimensions and bytes for white */
    size_t bytes;
    uint32_t width, height;    /* dimensions for pixels, zero for PNG */
    uint32_t depth, motion;    /* KILN_MESH_DEPTH_*, request motion for opaque coverage */
    uint32_t move, cut;        /* move only replaces the transform, cut discards the previous pose */
} KilnRenderMesh;
typedef struct KilnRenderMeshState {
    uint32_t size, requested, effective, drawn;
    uint64_t generation, frame;
    char detail[128];          /* empty on success */
    uint32_t depth, effective_depth, half_depth, motion;
    int32_t priority;
    uint32_t motion_requested;
} KilnRenderMeshState;

/* 1.0. One private program per mesh. Stages are straight-line programs padded
 * with zero. UV ops 1..6 and RGB ops 16..23 are listed in scene-textures-and-surfaces.
 * No user-supplied descriptors, addresses, shader bytecode or output state. */
#define KILN_MATERIAL_STOCK   0u
#define KILN_MATERIAL_GROUND  1u
#define KILN_MATERIAL_PROGRAM 2u
typedef struct KilnRenderMaterial {
    uint32_t size, kind;
    uint32_t vertex[4], fragment[4];
    float parameters[4];   /* ground mode uses linear gain RGB and positive reach */
    char detail[128];      /* written on return, empty on acceptance */
} KilnRenderMaterial;

/* 1.0. A picture of the world on a retained mesh: the newest finished one of a render texture's world captures
 * (KILN_RENDER_CAPTURE_WORLD), drawn by the game's own passes with their depth, exposure and anti-aliasing. All fields
 * belong to that one picture. It is never this frame's own: a new one shows when it is finished, and a texture whose
 * captures rest keeps its last. */
#define KILN_MESH_TEXTURE_NONE    0u  /* no texture is set: the mesh shows its own picture */
#define KILN_MESH_TEXTURE_WAITING 1u  /* set, no finished picture yet: still its own picture; detail says what is missing */
#define KILN_MESH_TEXTURE_SHOWN   2u
typedef struct KilnRenderMeshTexture {
    uint32_t size, state;      /* sizeof(KilnRenderMeshTexture), KILN_MESH_TEXTURE_* */
    KilnHandle texture;        /* the render texture set, 0: none */
    uint64_t frame;            /* the game's frame number it was captured in (gpu_frames counts the same), 0: none yet */
    uint32_t session;          /* client world number */
    uint32_t width, height;    /* the size used, from the top left corner of the image; may change from one to the next */
    float exposure;            /* the game's exposure of that frame, 0: not known */
    uint32_t has_camera;       /* 1: view and projection are that picture's */
    uint32_t reserved;
    float view[16], projection[16]; /* row vectors, reverse Z, with the frame's sampling offset */
    char detail[128];          /* empty when shown */
} KilnRenderMeshTexture;

/* What one finished frame cost (work_read). The graphics numbers are the game's own time stamps around the work it hands
 * to the graphics card, so they come two or three frames later; every number here is of the same frame. */
#define KILN_WORK_WAITING 0u  /* measuring has begun; the first finished frame is not in yet */
#define KILN_WORK_READY   1u
typedef struct KilnRenderWork {
    uint32_t size;          /* in: sizeof(KilnRenderWork) */
    uint32_t state;         /* KILN_WORK_* */
    uint64_t frame;         /* the game's number of the frame measured; 0: none yet */
    int64_t gpu_ns;         /* the whole frame's work on the graphics card; -1: not known, detail says why */
    int64_t pictures_ns;    /* processor time in Kiln: handing over pictures of the world */
    int64_t copies_ns;      /* ... recording their copies */
    int64_t meshes_ns;      /* ... drawing mods' meshes */
    int64_t views_ns;       /* ... running second views, without the game's own drawing of them */
    uint64_t view_frame;    /* view: the frame of its last measured drawing; 0: none */
    int64_t view_gpu_ns;    /* view: that drawing's work on the graphics card; -1: not known */
    char detail[128];       /* why a number is missing; empty when none is */
    uint32_t pairs;         /* command lists the game put time stamps around in that frame. It has room for 256 pairs and adds up
                             * 128 of them itself: its dynamic resolution goes by a part of the time from there on */
    uint32_t view_pairs;    /* of these, `view`'s, in its last measured drawing */
} KilnRenderWork;           /* 208 bytes */

/* One client-local photo, since 1.0. The hide is visible in the player's own view.
 * Only the game's local camera-distance and linked equipment decisions are borrowed. */
#define KILN_PHOTO_IDLE        0u
#define KILN_PHOTO_SETTLING    1u
#define KILN_PHOTO_RECORDED    2u
#define KILN_PHOTO_READY       3u
#define KILN_PHOTO_BUSY        4u
#define KILN_PHOTO_UNAVAILABLE 5u
#define KILN_PHOTO_TIMEOUT     6u
#define KILN_PHOTO_CANCELLED   7u
#define KILN_PHOTO_NO_SOURCE   8u
typedef struct KilnRenderPhoto {
    uint32_t size, state;
    uint64_t generation, frame;  /* monotonically increasing request and primary frame numbers */
    uint32_t frames, ready_ms, elapsed_ms;
    uint32_t body, equipment, unequipped; /* fresh observations at the last check */
} KilnRenderPhoto;

/* A local VisualOnly camera photo, since 1.0. The lease and revision must
 * already be applied. STOP requires the generation returned at admission. */
typedef struct KilnCameraPhotoRequest {
    uint32_t size, hide_local;
    uint64_t lease, revision, generation;
    uint32_t player, session;
    KilnRenderCapture capture;
} KilnCameraPhotoRequest;

typedef struct KilnCameraPhotoStamp {
    uint32_t size, hide_local;
    uint64_t lease, revision, frame; /* camera frame, independent of the recording number */
    uint32_t player, session;
    double position[3];             /* world metres */
    float rotation[4];              /* x, y, z, w */
    float fov, aspect, near_plane, far_plane; /* vertical radians and clip distances in metres */
    float x0, y0, x1, y1;
} KilnCameraPhotoStamp;

#define KILN_CAMERA_PHOTO_OK          0u
#define KILN_CAMERA_PHOTO_UNAVAILABLE 1u
#define KILN_CAMERA_PHOTO_BUSY        2u
#define KILN_CAMERA_PHOTO_REVISION    3u
#define KILN_CAMERA_PHOTO_DRAW        4u
#define KILN_CAMERA_PHOTO_SOURCE      5u
#define KILN_CAMERA_PHOTO_TIMEOUT     6u
#define KILN_CAMERA_PHOTO_CANCELLED   7u
typedef struct KilnCameraPhoto {
    uint32_t size, reason;
    uint64_t lease, revision;
    uint32_t player, session;
    KilnRenderPhoto progress;       /* latest admitted attempt */
    KilnCameraPhotoStamp picture;   /* currently displayed picture, frame 0 when unstamped */
    char detail[160];
} KilnCameraPhoto;

/* Client terrain mesher, since 1.0. Finite, ordered world bounds in metres.
 * capacity includes the chunk headers and padding. refresh requests one rebuild. */
typedef struct KilnTerrainRequest {
    uint32_t size, refresh;
    float minimum[3], maximum[3];
    uint64_t capacity;
} KilnTerrainRequest;

/* Each header is followed by nx*ny*nz uint16_t samples, x fastest (material in
 * the low byte, density in the high byte), padded to an 8-byte boundary.
 * Level 6 cells are half a metre. first is in cells relative to world zero. */
typedef struct KilnTerrainChunk {
    int32_t first[3];
    uint32_t extent[3];
    uint64_t age_ms;
} KilnTerrainChunk;

typedef struct KilnTerrainSnapshot {
    uint32_t size, refreshed;
    KilnTerrainRequest request;
    uint64_t revision, bytes, chunks, omitted;
    char detail[128];         /* source or refresh status, empty when ready */
    char omission[128];       /* last skipped read or chunk in this revision */
} KilnTerrainSnapshot;

/* ---- room for a second view of the world (1.0; limits.sceneViews) ----
 * The game sizes its renderer once, while it starts, for the two scenes it has itself. A mod that wants a second view of the
 * world says so in a content file (limits.sceneViews, {"min": 1}); Kiln then makes room for it in that start. This is what
 * came of it. Reading never changes anything and costs nothing between two reads. */
/* KilnRenderViews.state */
enum {
    KILN_RENDER_VIEWS_NONE = 0,    /* nothing was asked in this start: the game started as it always does */
    KILN_RENDER_VIEWS_WAITING = 1, /* there is room; no world yet */
    KILN_RENDER_VIEWS_READY = 2,   /* a second view can be made now, or there is one */
    KILN_RENDER_VIEWS_OFF = 3,     /* asked, and not possible now: reason */
};
/* KilnRenderViews.reason */
enum {
    KILN_RENDER_VIEWS_OK = 0,
    KILN_RENDER_VIEWS_NEEDS_RESTART = 1, /* a mod asked after the game had started: from the next start */
    KILN_RENDER_VIEWS_UNSUPPORTED = 2,   /* a part of the game Kiln needs was not found on this build */
    KILN_RENDER_VIEWS_LAYOUT = 3,        /* the game's world view is not laid out as Kiln knows it */
    KILN_RENDER_VIEWS_NO_WORLD = 4,      /* no world yet */
    KILN_RENDER_VIEWS_SCENES = 5,        /* every scene of the renderer is in use (previews and the view hold them) */
    KILN_RENDER_VIEWS_QUEUES = 6,        /* too few task queues are free in this world */
    KILN_RENDER_VIEWS_LIMIT = 7,         /* the game draws no more views in one frame: it would stay empty without a word */
    KILN_RENDER_VIEWS_DEVICE = 8,        /* this graphics card and upscaler hung with a second view (kiln.json overrides) */
    KILN_RENDER_VIEWS_SWITCHED_OFF = 9,  /* the player's setting (kiln.json graphics.secondView) */
    KILN_RENDER_VIEWS_MEMORY = 10,       /* this PC has too little free memory for one now */
    KILN_RENDER_VIEWS_TEXTURE = 11,      /* view_set: the render texture cannot take its pictures; detail says why */
    KILN_RENDER_VIEWS_LOST = 12,         /* view_set: the graphics card stopped answering; nothing more is drawn in this start */
    KILN_RENDER_VIEWS_FAILED = 13,       /* a refusal is retried. A caught fault ends second views until restart */
};
typedef struct KilnRenderViews {
    uint32_t size;        /* set to sizeof(KilnRenderViews) before calling */
    uint32_t state;       /* KILN_RENDER_VIEWS_NONE .. _OFF */
    uint32_t reason;      /* KILN_RENDER_VIEWS_OK .. _SWITCHED_OFF */
    uint32_t requested;   /* limits.sceneViews as this start took it, before the game's own code ran */
    uint32_t next_start;  /* what the mods ask for by now; other than requested: it counts from the next start */
    uint32_t room;        /* second views that can be there at the same time now, `views` of them included */
    uint32_t views;       /* scenes a second view holds (being made, live, or not yet given back) */
    uint32_t previews;    /* scenes Kiln's character previews hold */
    uint32_t scenes;      /* scenes the renderer was made with, the game's own two included */
    uint32_t queues;      /* the game's task queues (0: not read, no world) */
    uint32_t queues_used; /* of these, in use now */
    uint32_t drawn_limit; /* the game's own limit; it draws this many views in a frame and one more (0: not read) */
    uint32_t fog;         /* 1: the fog tiles were made with room for a second view */
    uint32_t reserved;    /* 0 */
    char detail[200];     /* why, in words, NUL-terminated; "" when nothing is wrong */
    uint64_t terrain_bytes;  /* memory the second views' own terrain holds now, beside the game's render memory */
    uint64_t moved_bytes;    /* since the game's start: what the game's full render memory could not give while a second view
                              * was there, and Kiln had the game take from its general memory instead */
    uint32_t terrain_blocks; /* terrain_bytes, in blocks; 0 once the game has given back the last of a view */
    uint32_t moved;          /* moved_bytes, in requests */
    uint32_t empty;          /* requests that stayed empty all the same: something of the game's is not drawn */
    uint32_t holds;          /* second views that hold memory now; 0: nothing of Kiln's is in the game's allocator */
} KilnRenderViews;           /* 288 bytes */

/* ---- a second view of the world (1.0) ----
 * The world from another place: its terrain, sky and light, drawn by the game itself into the mod's render texture, which
 * shows on meshes and on the screen like any other. limits.sceneViews makes the room for it at the game's start.
 * The view has settings of its own, never the player's, and is drawn in one game frame out of `every`. In a frame without a
 * drawing it costs nothing. Its size, then its rate follow budget_ms, unless KILN_RENDER_VIEW_FIXED is set. */
/* KilnRenderView.flags */
enum {
    KILN_RENDER_VIEW_HIDDEN = 1,  /* keep it, and do nothing for it until this is off again */
    KILN_RENDER_VIEW_CUT = 2,     /* this pose is another place, not a movement (found by itself past 8 m) */
    KILN_RENDER_VIEW_CORNERS = 4, /* the lens is the opening between `corners`; rotation and fov are not used */
    KILN_RENDER_VIEW_FIXED = 8,   /* scale and every stay as they are asked for */
};
/* KilnRenderView.features: what the game's renderer does for this view. */
enum {
    KILN_RENDER_VIEW_SHADOWS = 1,
    KILN_RENDER_VIEW_FOG = 2,                 /* with the sky's haze; needs SHADOWS */
    KILN_RENDER_VIEW_OCCLUSION = 4,           /* ambient occlusion: the dark in corners */
    KILN_RENDER_VIEW_GRASS = 8,               /* grass and small plants on the ground */
    KILN_RENDER_VIEW_GRASS_MOVEMENT = 16,
    KILN_RENDER_VIEW_CONTACT_SHADOWS = 32,
    KILN_RENDER_VIEW_BLOOM = 64,
    KILN_RENDER_VIEW_WATER = 128,             /* two more of the game's task queues; needs SHADOWS */
    KILN_RENDER_VIEW_REFLECTIONS = 256,       /* reflections in the picture's own space */
    KILN_RENDER_VIEW_SNOW = 512,
    KILN_RENDER_VIEW_BOUNCED_LIGHT = 1024,    /* hung graphics cards in a second view: the log warns */
    KILN_RENDER_VIEW_WORLD_DISTANCE = 2048,   /* the world's distance field: the same */
    KILN_RENDER_VIEW_ALL = 4095,
};
/* Optional tail of KilnRenderView. Zero numbers select the defaults. The first two switches include plants with objects. */
enum {
    KILN_RENDER_VIEW_NO_OBJECTS = 1,
    KILN_RENDER_VIEW_NO_ACTORS = 2,
    KILN_RENDER_VIEW_NO_SELF = 4
};
typedef struct KilnRenderViewContent {
    uint32_t omit;                /* NO_OBJECTS, NO_ACTORS, NO_SELF */
    uint32_t objects, actors, parts; /* 256 objects, 96 actors, 24 parts per actor */
    float object_range, actor_range; /* 160 and 120 metres */
} KilnRenderViewContent;

/* Several reasons can apply in a single drawing. */
enum {
    KILN_RENDER_VIEW_DISABLED = 1,
    KILN_RENDER_VIEW_MISSING = 2,     /* this build lacks a function or layout */
    KILN_RENDER_VIEW_INVALID = 4,     /* missing model, bad table or stale handle */
    KILN_RENDER_VIEW_FULL = 8,
    KILN_RENDER_VIEW_BUDGET = 16,
    KILN_RENDER_VIEW_CLOTH = 32,
    KILN_RENDER_VIEW_PARTS = 64,
    KILN_RENDER_VIEW_POSE = 128,
    KILN_RENDER_VIEW_LOCAL = 256,     /* local character excluded */
    KILN_RENDER_VIEW_DISTANCE = 512,
    KILN_RENDER_VIEW_ALLOCATION = 1024,
    KILN_RENDER_VIEW_SCANNING = 2048
};
typedef struct KilnRenderViewCount {
    float ms;                      /* processor time for this drawing */
    uint32_t shown, waiting, omitted, failed, removed, reasons, scanned;
} KilnRenderViewCount;
typedef struct KilnRenderViewContents {
    uint64_t frame;                /* game frame of the drawing, independent of graphics timings */
    KilnRenderViewCount objects, plants, actors;
} KilnRenderViewContents;

typedef struct KilnRenderView {
    uint32_t size;            /* sizeof(KilnRenderView) */
    uint32_t flags;           /* KILN_RENDER_VIEW_HIDDEN .. _FIXED */
    KilnHandle texture;       /* where its pictures go: the same mod's; its size is the picture's, 256 x 256 at least */
    double position[3];       /* of the eye, metres in the world */
    double corners[4][3];     /* with CORNERS: lower left, lower right, upper right, upper left, as the eye sees them */
    float rotation[4];        /* x, y, z, w, as KilnRenderCamera's */
    float fov;                /* up and down, radians */
    float near_plane;         /* metres; 0: the game's own */
    float far_plane;          /* metres; 0: the game's own */
    uint32_t every;           /* drawn in one game frame out of this many, 1 .. 600; 0: 3 */
    float budget_ms;          /* graphics time it may take on average for each game frame; 0: 1.5 */
    float scale;              /* the largest part of the picture's width and height that is drawn; 0: 1 */
    uint32_t features;        /* KILN_RENDER_VIEW_SHADOWS .. */
    uint32_t shadow_maps;     /* 1 .. 6 */
    uint32_t shadow_size;     /* pixels, 256 .. 4096 */
    uint32_t shadow_quality;  /* 0 .. 3 */
    uint32_t light_shadows;   /* shadows of lamps and fires, 0 .. 4 */
    uint32_t fog;             /* 0 Low .. 3 Ultra */
    uint32_t occlusion;       /* 0 .. 2 */
    float occlusion_scale;    /* of the picture's size, 0.25 .. 1 */
    uint32_t reflections;     /* 0 Low .. 3 Ultra */
    uint32_t water;           /* 0 Low .. 3 Ultra */
    float detail[3];          /* metres up to which the terrain is finest, fine and coarse, growing */
    uint32_t reserved;        /* 0 */
    KilnRenderViewContent content; /* optional after the original 232 bytes */
} KilnRenderView;             /* 256 bytes */

/* KilnRenderViewState.state */
enum {
    KILN_RENDER_VIEW_WAITING = 0,  /* not there yet: reason says for what it waits */
    KILN_RENDER_VIEW_MAKING = 1,
    KILN_RENDER_VIEW_LOADING = 2,  /* its place's terrain is loading: no picture yet, or a coarse one after 20 seconds */
    KILN_RENDER_VIEW_LIVE = 3,
    KILN_RENDER_VIEW_ENDED = 4,
};
typedef struct KilnRenderViewState {
    uint32_t size;            /* sizeof(KilnRenderViewState) */
    uint32_t state;           /* KILN_RENDER_VIEW_WAITING .. _ENDED */
    uint32_t reason;          /* KILN_RENDER_VIEWS_OK .. _FAILED */
    uint32_t flags;           /* KILN_RENDER_VIEW_* as set */
    KilnHandle texture;
    uint64_t drawn;           /* drawings so far */
    uint64_t skipped;         /* times it was its turn and it could not be drawn */
    uint64_t age;             /* game frames since the last drawing; UINT64_MAX: none yet */
    uint32_t width, height;   /* the picture's */
    uint32_t used_width, used_height; /* the last drawing's own size; the picture is stretched over the whole texture */
    uint32_t every;           /* the step in use now */
    float scale;              /* in use now */
    double position[3];       /* the last drawing's, with everything below */
    float rotation[4];
    float fov;                /* the straight lens the game got: with corners it covers the opening */
    float aspect;
    float near_plane, far_plane;
    float shift[2];           /* where the lens' middle lies in the picture: 0, 0 in its middle, 1 at its right and upper edge */
    float drawing_ms;         /* graphics time of one drawing, average of the last ones; negative: unknown */
    float average_ms;         /* the same for each game frame; negative: unknown */
    float step_ms;            /* processor time of the last drawing on the game's own thread: stepping its scene */
    float record_ms;          /* ... and recording it */
    uint32_t features;        /* in use now */
    uint32_t made;            /* how often the game made it (again after each change of world) */
    char detail[200];         /* why, in words; "" when nothing is wrong */
    KilnRenderViewContents content; /* optional after the original 360 bytes */
} KilnRenderViewState;        /* 464 bytes */

typedef struct KilnRenderApi {
    KilnServiceHeader header; /* { sizeof(KilnRenderApi), KILN_RENDER_VERSION } */
    KilnResult(KILN_CALL* status)(KilnRenderStatus* out);

    /* ---- frames ---- */
    KilnResult(KILN_CALL* acquire_frames)(KilnOwner owner, KilnHandle* out);
    KilnResult(KILN_CALL* release)(KilnHandle handle);

    /* ---- camera (any thread) ----
     * camera: KILN_ERR_UNAVAILABLE when feature render.camera is off (out->available = 0, the rest zero).
     * world_to_screen: pixels of a world point with the latest camera on a screen of width x height (0 = the swapchain's
     *   size). out = {x, y, depth (metres along the view)}. Returns false when the camera is not valid or the point is
     *   behind the near plane (out still holds the projection then, mirrored: do not draw it). */
    KilnResult(KILN_CALL* camera)(KilnRenderCamera* out);
    bool(KILN_CALL* world_to_screen)(const double world[3], float width, float height, float out[3]);

    /* ---- drawing (inside a kiln.ui frame callback; pixels; colours 0xRRGGBBAA) ---- */
    void(KILN_CALL* line)(float x0, float y0, float x1, float y1, uint32_t rgba, float thickness);
    void(KILN_CALL* rect)(float x0, float y0, float x1, float y1, uint32_t rgba, float rounding, float thickness, int32_t filled);
    /* segments 0 = automatic */
    void(KILN_CALL* circle)(float x, float y, float radius, uint32_t rgba, int32_t segments, float thickness, int32_t filled);
    void(KILN_CALL* triangle)(float x0, float y0, float x1, float y1, float x2, float y2, uint32_t rgba, float thickness, int32_t filled);
    /* xy = count pairs; filled draws a convex polygon */
    void(KILN_CALL* polyline)(const float* xy, uint32_t count, uint32_t rgba, float thickness, int32_t closed, int32_t filled);
    /* size 0 = the default font size; flags KILN_RENDER_TEXT_* */
    void(KILN_CALL* text)(float x, float y, uint32_t rgba, float size, uint32_t flags, KilnStr text);
    void(KILN_CALL* text_size)(KilnStr text, float size, float* width, float* height);
    /* an image from kiln.ui image_load, stretched over the rectangle; uv 0..1; tint 0xFFFFFFFF = as is */
    void(KILN_CALL* image)(KilnHandle image, float x0, float y0, float x1, float y1, float u0, float v0, float u1, float v1, uint32_t tint);

    /* ---- outlines (v2, since 0.2.0-dev.30.3; check header.size, see "Outlines" above; any thread) ----
     * outline: a new request (out = its handle). KILN_ERR_UNAVAILABLE: a server, feature ui.world_outline off, kiln.world
     *   without client-world wraps, or the mechanism failed (outline_status' detail says which). KILN_ERR_INVALID_ARGUMENT:
     *   owner 0, entity 0, opts NULL or short, alpha 0, an unknown flag, reserved not 0. KILN_ERR_BUFFER_TOO_SMALL: the
     *   owner holds 1024 live requests already. flags: PULSE, THROUGH_WALLS (v3 and later) and NO_SHAPES (v9 and later); a core
     *   older than a flag's version refuses it.
     * outline_info: a request's state (also after it ended, until the owner's next outline_clear or 4096 newer ended
     *   requests). KILN_ERR_NOT_FOUND: an unknown handle.
     * outline_remove: ends one request (its entity's group is given back at the next client step). KILN_ERR_NOT_FOUND.
     * outline_clear: ends every request of the owner (a mod's unload calls it); KILN_OK also when it had none.
     * outline_status: counts and why it is off. */
    KilnResult(KILN_CALL* outline)(KilnOwner owner, KilnEntity entity, const KilnRenderOutline* opts, KilnHandle* out);
    KilnResult(KILN_CALL* outline_info)(KilnHandle handle, KilnRenderOutlineInfo* out);
    KilnResult(KILN_CALL* outline_remove)(KilnHandle handle);
    KilnResult(KILN_CALL* outline_clear)(KilnOwner owner);
    KilnResult(KILN_CALL* outline_status)(KilnRenderOutlineStatus* out);

    /* ---- styled text (v4, since 0.2.0-dev.32.2; inside a frame callback) ----
     * Check header.size >= offsetof(KilnRenderApi, text_styled) + sizeof(void*) before using this tail.
     * text: NUL-terminated UTF-8. size_units <= 0 selects the style's default; the size is the font's em, as the game
     * sizes its text: units * min(viewport_width / 1920, viewport_height / 1080) pixels per em, without Kiln's dpi_scale.
     * PLAYER_NAME and HINT use the bundle's small size; TITLE uses caps_xlarge; the others use the stored style size.
     * Only CENTER_X, CENTER_Y and RIGHT are used (RIGHT wins). The style supplies regular/bold game face, uppercase
     * (ASCII + Latin-1 letters), tracking, fill, shadow and outline. Shadow is drawn first at its scaled offset, then
     * eight outline copies at +/-1 px including diagonals, then fill. Outline thickness is a 1 px approximation
     * independent of the stored outlineSize; italic is not supported. Inactive properties use plain defaults.
     * NONE, unknown or unreadable style: existing text(x,y,white,size_units,0,text), without alignment or effects.
     * KILN_ERR_WRONG_THREAD outside a frame; KILN_ERR_INVALID_ARGUMENT for NULL text or non-finite x/y/size;
     * KILN_OK for an empty text or a plain fallback. */
    KilnResult(KILN_CALL* text_styled)(uint32_t style, float x, float y, const char* text, float size_units, uint32_t flags);

    /* ---- mesh shapes (v5, since 0.2.0-dev.32.13; any thread) ----
     * Check header.size >= offsetof(KilnRenderApi, outline_shape_status) + sizeof(void*) before using this tail.
     * outline_shape: the request's shape (KilnRenderOutlineShape; its state says whether there is one). head NULL: only
     *   the record (cheap: call it per frame and read the head again when model_key changes). head non-NULL: also copies
     *   the model head; KILN_ERR_BUFFER_TOO_SMALL (record filled, nothing copied) when cap < head_bytes.
     *   KILN_ERR_NOT_FOUND: an unknown handle. KILN_ERR_INVALID_ARGUMENT: out NULL or short.
     * outline_shape_status: whether mesh shapes work here, and why not. */
    KilnResult(KILN_CALL* outline_shape)(KilnHandle handle, KilnRenderOutlineShape* out, void* head, uint32_t cap);
    KilnResult(KILN_CALL* outline_shape_status)(KilnRenderShapeStatus* out);
    /* ---- v6 (since 0.2.0-dev.32.14; check header.size >= offsetof(KilnRenderApi, texture_status) + sizeof(void*)) ----
     * image_quad: inside a frame callback, a kiln.ui image (image_load, item icons, texture_image's) over any four-sided
     *   area: xy = 4 corners in pixels (x, y pairs, in order round the quad), uv = their texture coordinates (0..1). The
     *   texture is interpolated across each of the quad's two triangles (affine: split a large perspective quad into
     *   cells). NULL xy or uv, a non-finite value or an image not uploaded yet: nothing drawn.
     * texture_create: a render texture of width x height (1..4096). KILN_OK with a handle also when it is refused or there
     *   are no render textures here: texture_info says FAILED or UNAVAILABLE and why (owner 0: Kiln's own, which never
     *   retires). KILN_ERR_INVALID_ARGUMENT: out NULL, a size out of range. KILN_ERR_REVOKED: the owner is retiring.
     * texture_capture: asks for a capture (KilnRenderCapture). KILN_OK: queued (or stopped, with STOP). KILN_ERR_UNAVAILABLE:
     *   refused, texture_info's refusal says why (the reason an ended, failed or unavailable texture has; OVERLAY_OFF,
     *   UNREADABLE, FORMAT, MEMORY_LIMIT for read-back). A request replaces the texture's waiting or repeating one.
     *   KILN_ERR_INVALID_ARGUMENT: a short record, an unknown flag, reserved not 0, a rectangle outside 0..1 or empty, interval_ms out of range with REPEAT.
     *   KILN_ERR_NOT_FOUND: unknown handle.
     * texture_info: KILN_ERR_NOT_FOUND for an unknown handle; KILN_ERR_INVALID_ARGUMENT for a short record.
     * texture_image: the texture's kiln.ui image handle (borrowed: never image_free it), drawn with image, image_ex,
     *   kiln.render image and image_quad; it draws nothing until READY. 0 once ENDED or FAILED.
     * texture_read: the last capture's read-back pixels (asked with READBACK): width * height * 4 bytes of 8-bit sRGB RGBA,
     *   rows top down, alpha 255. KILN_ERR_BUFFER_TOO_SMALL (*bytes says how many), KILN_ERR_UNAVAILABLE: none ready yet
     *   (flags has no PIXELS). bytes may be NULL.
     * texture_release: ends one (idempotent: KILN_OK again). texture_clear: ends every texture of the owner and forgets its
     *   ended handles. texture_status: counts, and why textures are off. KILN_ERR_NOT_FOUND: an unknown texture handle. */
    void(KILN_CALL* image_quad)(KilnHandle image, const float* xy, const float* uv, uint32_t tint);
    KilnResult(KILN_CALL* texture_create)(KilnOwner owner, uint32_t width, uint32_t height, KilnHandle* out);
    KilnResult(KILN_CALL* texture_capture)(KilnHandle texture, const KilnRenderCapture* request);
    KilnResult(KILN_CALL* texture_info)(KilnHandle texture, KilnRenderTextureInfo* out);
    KilnResult(KILN_CALL* texture_image)(KilnHandle texture, KilnHandle* out_ui_image);
    KilnResult(KILN_CALL* texture_read)(KilnHandle texture, uint8_t* rgba, size_t capacity, size_t* bytes);
    KilnResult(KILN_CALL* texture_release)(KilnHandle texture);
    KilnResult(KILN_CALL* texture_clear)(KilnOwner owner);
    KilnResult(KILN_CALL* texture_status)(KilnRenderTextureStatus* out);
    /* ---- v7 (since 0.2.0-dev.32.16; check header.size >= offsetof(KilnRenderApi, faces_status) + sizeof(void*)) ----
     * faces_create: a face batch of `count` faces (0..131,072; faces may be NULL when 0) at batch->origin. KILN_OK with a
     *   handle also when it is refused or there are no world faces here: faces_info says FAILED or UNAVAILABLE and why
     *   (owner 0: Kiln's own, which never retires). KILN_ERR_INVALID_ARGUMENT: out or batch NULL, a short batch record,
     *   an unknown flag or depth mode, reserved not 0, a value out of its range, a face with a non-finite value or one
     *   beyond 65,536 m of the origin, count over 131,072. KILN_ERR_REVOKED: the owner is retiring.
     *   With KILN_RENDER_FACES_RINGS the records are KilnRenderRing: also refused with CULL_BACK, another depth mode, an
     *   occluded alpha or a bias, and for a ring out of its ranges.
     * faces_set: replaces all of a live batch's faces (count 0 empties it). KILN_ERR_UNAVAILABLE: over the owner's or the
     *   total face limit (the old faces stay; faces_info's refusal is FACE_LIMIT) or the batch is not live.
     * faces_options: replaces a live batch's flags, origin, depth mode, bias and priority (moving or hiding it costs
     *   no face copy). KILN_ERR_UNAVAILABLE: not live. KILN_ERR_INVALID_ARGUMENT: also for a change of KILN_RENDER_FACES_RINGS.
     * faces_info: KILN_ERR_INVALID_ARGUMENT for a short record.
     * faces_release: ends one (idempotent). faces_clear: ends every batch of the owner and forgets them all.
     * faces_set, faces_options, faces_info, faces_release: KILN_ERR_NOT_FOUND for an unknown handle (or one faces_clear forgot).
     * faces_status: counts, the budget, and why faces or depth are off; KILN_ERR_INVALID_ARGUMENT for a short record. */
    KilnResult(KILN_CALL* faces_create)(KilnOwner owner, const KilnRenderFaceBatch* batch, const KilnRenderFace* faces,
                                        uint32_t count, KilnHandle* out);
    KilnResult(KILN_CALL* faces_set)(KilnHandle batch, const KilnRenderFace* faces, uint32_t count);
    KilnResult(KILN_CALL* faces_options)(KilnHandle batch, const KilnRenderFaceBatch* options);
    KilnResult(KILN_CALL* faces_info)(KilnHandle batch, KilnRenderFaceInfo* out);
    KilnResult(KILN_CALL* faces_release)(KilnHandle batch);
    KilnResult(KILN_CALL* faces_clear)(KilnOwner owner);
    KilnResult(KILN_CALL* faces_status)(KilnRenderFacesStatus* out);
    /* ---- v8 (since 0.2.0-dev.32.17; check header.size >= offsetof(KilnRenderApi, gpu_frames) + sizeof(void*)) ----
     * gpu_frames: the GPU frame clock (KilnRenderGpuFrames above). KILN_OK with available 1 or 0 (detail says why);
     *   KILN_ERR_INVALID_ARGUMENT: out NULL or out->size short. Any thread. */
    KilnResult(KILN_CALL* gpu_frames)(KilnRenderGpuFrames* out);
    /* ---- scene surfaces (0.2.0-dev.33.3, appended without a version bump: check header.size >= offsetof(KilnRenderApi,
     * surface_status) + sizeof(void*) and the members non-NULL) ----
     * surface_create: a surface (KilnRenderSurface above). KILN_OK with a handle also where there are no surfaces here:
     *   surface_info says UNAVAILABLE and why (owner 0: Kiln's own). With `replaces`, that surface ends (REPLACED) in the
     *   same step. KILN_ERR_INVALID_ARGUMENT: out or surface NULL, a short record, an unknown flag or depth mode, a value
     *   out of its range, right or up zero or parallel, texture 0. KILN_ERR_NOT_FOUND: `replaces` is no live surface of
     *   the owner. KILN_ERR_REVOKED: the owner is retiring.
     * surface_info: KILN_ERR_NOT_FOUND for an unknown handle; KILN_ERR_INVALID_ARGUMENT for a short record.
     * surface_release: ends one (idempotent). surface_clear: ends every surface of the owner and forgets them all.
     * surface_status: counts and why surfaces or their depth are off; KILN_ERR_INVALID_ARGUMENT for a short record. */
    KilnResult(KILN_CALL* surface_create)(KilnOwner owner, const KilnRenderSurface* surface, KilnHandle* out);
    KilnResult(KILN_CALL* surface_info)(KilnHandle surface, KilnRenderSurfaceInfo* out);
    KilnResult(KILN_CALL* surface_release)(KilnHandle surface);
    KilnResult(KILN_CALL* surface_clear)(KilnOwner owner);
    KilnResult(KILN_CALL* surface_status)(KilnRenderSurfaceStatus* out);
    /* ---- held-weapon mesh glow (0.2.0-dev.33.10, appended without a version bump: check
     * header.size >= offsetof(KilnRenderApi, glow_status) + sizeof(void*) and non-NULL) ----
     * glow_set: sets or updates this owner's glow for glow->entity. KILN_ERR_INVALID_ARGUMENT for bad size/entity/
     *   colour/intensity/pulse/flags/reserved. KILN_ERR_REVOKED for a retired owner. KILN_ERR_UNAVAILABLE when the
     *   client mechanism is off or faulted (glow_status says why).
     * glow_clear: removes this owner's glow for entity (idempotent).
     * glow_clear_owner: removes all glows of owner (also called automatically on owner retirement).
     * glow_status: counts and availability detail. */
    KilnResult(KILN_CALL* glow_set)(KilnOwner owner, const KilnRenderGlow* glow);
    KilnResult(KILN_CALL* glow_clear)(KilnOwner owner, KilnEntity entity);
    KilnResult(KILN_CALL* glow_clear_owner)(KilnOwner owner);
    KilnResult(KILN_CALL* glow_status)(KilnRenderGlowStatus* out);
    /* ---- whole-character overlays (1.0, appended without a version bump: check
     * header.size >= offsetof(KilnRenderApi, overlay_status) + sizeof(void*) and non-NULL) ----
     * overlay_image_create: an image from a PNG's bytes (read before the call returns; up to 4096 x 4096), usable in any
     *   of this owner's layers. The same bytes are held once. KILN_ERR_INVALID_ARGUMENT: out or png NULL, not a PNG.
     *   KILN_ERR_UNAVAILABLE: overlays are off here (overlay_status says why). KILN_ERR_REVOKED: a retired owner.
     * overlay_image_destroy: ends it; layers that use it are no longer drawn. KILN_ERR_NOT_FOUND: not this owner's.
     * overlay_set: replaces this owner's layers on entity, the first at the bottom; count 0 takes them off (layers may
     *   then be NULL). Owners' layers stack in the order of their owner ids. No limit on layers. What is set belongs to the
     *   client world it was set in. KILN_ERR_INVALID_ARGUMENT: entity 0, layers NULL with a count, a short record, an
     *   unknown flag, a value out of its range. KILN_ERR_NOT_FOUND: an image that is not this owner's. KILN_ERR_UNAVAILABLE
     *   and KILN_ERR_REVOKED as above (taking layers off always works).
     * overlay_clear_owner: every layer and image of owner (also done when the owner retires).
     * overlay_status: counts and why overlays are off.
     * The overlay block goes into the game's shaders only when a mod uses overlays. Kiln sees that at start for a managed
     * mod. A native mod's first overlay_image_create or overlay_set says it: made while the mod loads, it counts for this
     * start; made later, overlays stay off, overlay_status asks for a restart, and Kiln remembers it for that restart. */
    KilnResult(KILN_CALL* overlay_image_create)(KilnOwner owner, const void* png, size_t size, uint64_t* out);
    KilnResult(KILN_CALL* overlay_image_destroy)(KilnOwner owner, uint64_t image);
    KilnResult(KILN_CALL* overlay_set)(KilnOwner owner, KilnEntity entity, const KilnRenderOverlayLayer* layers, uint32_t count);
    KilnResult(KILN_CALL* overlay_clear_owner)(KilnOwner owner);
    KilnResult(KILN_CALL* overlay_status)(KilnRenderOverlayStatus* out);
    /* ---- colours of one entity's model (0.2.0-dev.33.28, appended without a version bump: check
     * header.size >= offsetof(KilnRenderApi, model_colors_status) + sizeof(void*) and non-NULL) ----
     * model_colors_set: sets this owner's colours for colors->entity. KILN_ERR_INVALID_ARGUMENT: a short record,
     *   entity 0, a value out of its range, or unknown flags. Flag 1 requires KilnRenderModelDyes.
     *   KILN_ERR_UNAVAILABLE: off here (model_colors_status says why).
     *   KILN_ERR_REVOKED: a retired owner.
     * model_colors_clear: ends this owner's for entity, back over fade_ms (idempotent).
     * model_colors_clear_owner: ends everything of owner at once (also done when the owner retires).
     * model_colors_status: counts and why they are off; KILN_ERR_INVALID_ARGUMENT for a short record.
     * What is set belongs to the client world it was set in, and stays while its entity is out of sight. */
    KilnResult(KILN_CALL* model_colors_set)(KilnOwner owner, const KilnRenderModelColors* colors);
    KilnResult(KILN_CALL* model_colors_clear)(KilnOwner owner, KilnEntity entity, uint32_t fade_ms);
    KilnResult(KILN_CALL* model_colors_clear_owner)(KilnOwner owner);
    KilnResult(KILN_CALL* model_colors_status)(KilnRenderModelColorsStatus* out);
    /* ---- pixel upload (0.2.0-dev.33.42, issue #440, appended at 456 without a version bump: check
     * header.size >= offsetof(KilnRenderApi, texture_reads) + sizeof(void*) and non-NULL) ----
     * texture_set_pixels: puts a mod's own picture on the texture: 8-bit sRGB RGBA, straight alpha, rows top down, exactly
     *   width * height * 4 bytes. The bytes are copied. KILN_OK: taken; the old picture stays until this one is on the
     *   graphics card. KILN_ERR_INVALID_ARGUMENT: NULL, another size, an unknown flag. KILN_ERR_NOT_FOUND: a handle that is
     *   none (any more). KILN_ERR_UNAVAILABLE: refused; texture_info's refusal and detail say why, and the old picture
     *   stays. flags: KILN_RENDER_TEXTURE_SET_*.
     * texture_set_png: the same from a PNG's bytes (up to 64 MiB). KILN_ERR_INVALID_ARGUMENT also when it cannot be read or
     *   is not of the texture's size (texture_info's detail says which, with both sizes).
     * texture_reads: what the texture shows now, its mip levels and its memory. KILN_ERR_INVALID_ARGUMENT: a short record.
     *   KILN_ERR_NOT_FOUND: a handle that is none (any more). */
    KilnResult(KILN_CALL* texture_set_pixels)(KilnHandle texture, const void* rgba, size_t size, uint32_t flags);
    KilnResult(KILN_CALL* texture_set_png)(KilnHandle texture, const void* png, size_t size, uint32_t flags);
    KilnResult(KILN_CALL* texture_reads)(KilnHandle texture, KilnRenderTextureReads* out);
    /* 1.0. Only the geometry of area is used. Poll with the same owner. NULL out releases the request.
     * Check header.size through surface_probe_read and both pointers first. */
    KilnResult(KILN_CALL* surface_probe)(KilnOwner owner, const KilnRenderSurface* area, KilnHandle* out);
    KilnResult(KILN_CALL* surface_probe_read)(KilnOwner owner, KilnHandle probe, KilnRenderProbe* out);
    /* 1.0. Check header.size through stages_read and both members. Watch a nonempty mask on this
     * client, poll the cached result with the same owner. NULL out in stages_read ends the watch.
     * A read alone never subscribes. An ended watch or a different owner returns KILN_ERR_NOT_FOUND. */
    KilnResult(KILN_CALL* stages_watch)(KilnOwner owner, uint32_t mask, KilnHandle* out);
    KilnResult(KILN_CALL* stages_read)(KilnOwner owner, KilnHandle watch, KilnRenderStages* out);
    /* 1.0. mesh_draw copies all inputs. Zero handle creates, nonzero replaces a draw owned by
     * this caller. mesh_read polls its current generation or releases it when out is NULL. */
    KilnResult(KILN_CALL* mesh_draw)(KilnOwner owner, KilnHandle handle, const KilnRenderMesh* model, KilnHandle* out);
    KilnResult(KILN_CALL* mesh_read)(KilnOwner owner, KilnHandle handle, KilnRenderMeshState* out);
    /* Cook against this model's depth and texture layout. Poll mesh_read for driver rejection. */
    KilnResult(KILN_CALL* mesh_material)(KilnOwner owner, KilnHandle handle, KilnRenderMaterial* material);
    /* 1.0. One shot before the HUD. NULL request reads, STOP cancels, otherwise only
     * READBACK and the rectangle apply. Check out->state even on KILN_OK (busy, missing links).
     * A previous complete image stays visible until publication. Owner required on every call. */
    KilnResult(KILN_CALL* texture_photo)(KilnOwner owner, KilnHandle texture, const KilnRenderCapture* request, KilnRenderPhoto* out);
    /* 1.0, any thread. Zero handle creates, nonzero replaces the owner's box with a fresh revision.
     * NULL out ends the watch. NULL data reads counters and required bytes. A short buffer
     * returns KILN_ERR_BUFFER_TOO_SMALL with updated counters and no partial records. */
    KilnResult(KILN_CALL* terrain_watch)(KilnOwner owner, KilnHandle handle, const KilnTerrainRequest* request, KilnHandle* out);
    KilnResult(KILN_CALL* terrain_read)(KilnOwner owner, KilnHandle handle, KilnTerrainSnapshot* out, uint8_t* data, size_t capacity);
    /* Since 1.0. Null request reads. A refusal or cancellation keeps the previous picture and stamp together.
     * hide_local=0 leaves visibility to the game. A successful request starts a three second deadline. */
    KilnResult(KILN_CALL* camera_photo)(KilnOwner owner, KilnHandle texture, const KilnCameraPhotoRequest* request, KilnCameraPhoto* out);
    /* ---- outline colours and living copies (1.0; check header.size through outline_copy and all four pointers) ----
     * outline_set_color: another colour for a running request, every frame if wanted. The outline stays on: the same
     *   handle, the same place among the others, no gap. Requests that shared a group and now differ part. rgba is
     *   0xRRGGBBAA, alpha 0 is refused (INVALID_ARGUMENT); pulse 0 or 1. NOT_FOUND: ended, or never a request.
     * outline_color: what a request asks for and what shows. outline_colors: how many colours can show at once now.
     * outline_copy: what became of a KILN_RENDER_OUTLINE_COPY request's copy; handle 0 reads the counts and detail. */
    KilnResult(KILN_CALL* outline_set_color)(KilnHandle outline, uint32_t rgba, uint32_t pulse);
    KilnResult(KILN_CALL* outline_color)(KilnHandle outline, KilnRenderOutlineColor* out);
    KilnResult(KILN_CALL* outline_colors)(KilnRenderOutlineColors* out);
    KilnResult(KILN_CALL* outline_copy)(KilnHandle outline, KilnRenderOutlineCopy* out);
    /* Since 1.0, any thread. The room this start made for a second view of the world, and why there is none. Never makes a
     * view, a link or a request. */
    KilnResult(KILN_CALL* view_room)(KilnRenderViews* out);
    /* ---- a picture of the world on a mesh, and what a frame costs (1.0; check header.size through work_read) ----
     * mesh_texture: the mesh shows this render texture's picture of the world (KILN_RENDER_CAPTURE_WORLD, one or
     * repeated) in place of its own, from the first finished one on; texture 0 goes back to its own. The texture must be
     * the same mod's. Changing the mesh or its material keeps it. out: as mesh_texture_read, or why it was refused.
     * mesh_texture_read: which picture the last drawn frame can show, with the camera it was taken with.
     * work_read: what one finished frame cost. Asking starts the measuring; it ends about two seconds after the last
     * question. view: 0, or a second view whose own share is wanted too. */
    KilnResult(KILN_CALL* mesh_texture)(KilnOwner owner, KilnHandle mesh, KilnHandle texture, KilnRenderMeshTexture* out);
    KilnResult(KILN_CALL* mesh_texture_read)(KilnOwner owner, KilnHandle mesh, KilnRenderMeshTexture* out);
    KilnResult(KILN_CALL* work_read)(KilnHandle view, KilnRenderWork* out);
    /* ---- a second view of the world (1.0; check header.size through view_read; any thread) ----
     * view_set: handle 0 makes one, else changes that one; all of `view` counts each time. KILN_OK: taken; what comes of it
     *   is in view_read. The texture cannot change. KILN_ERR_INVALID_ARGUMENT: a short record, a value out of its range or not finite,
     *   corners that are no opening, another texture. KILN_ERR_NOT_FOUND: not this mod's view, or ended; or not its texture.
     *   KILN_ERR_REVOKED: the mod is unloading. KILN_ERR_UNAVAILABLE: the game is closing.
     * view_read: the view as it is now. NULL ends it: at once for the mod, in the game once the graphics card is done with it. */
    KilnResult(KILN_CALL* view_set)(KilnOwner owner, KilnHandle handle, const KilnRenderView* view, KilnHandle* out);
    KilnResult(KILN_CALL* view_read)(KilnOwner owner, KilnHandle handle, KilnRenderViewState* out);
} KilnRenderApi;

#ifdef __cplusplus
static_assert(sizeof(KilnRenderOutline) == 24, "KilnRenderOutline is 24 bytes");
static_assert(offsetof(KilnRenderOutlineInfo, position_ok) == 24 && sizeof(KilnRenderOutlineInfo) == 56,
              "KilnRenderOutlineInfo: 24 bytes through merged, the position appended (56)");
static_assert(sizeof(KilnRenderOutlineStatus) == 208, "KilnRenderOutlineStatus is 208 bytes");
static_assert(offsetof(KilnRenderApi, image) == 104, "v1 ends with image at 104 (112 bytes)");
static_assert(offsetof(KilnRenderApi, outline) == 112, "v2 outlines are appended at 112");
static_assert(offsetof(KilnRenderApi, outline_status) == 144, "v2/v3 end at 152 bytes");
static_assert(offsetof(KilnRenderApi, text_styled) == 152, "v4 styled text is appended at 152");
static_assert(sizeof(KilnRenderOutlineShape) == 80, "KilnRenderOutlineShape is 80 bytes");
static_assert(sizeof(KilnRenderShapeStatus) == 184, "KilnRenderShapeStatus is 184 bytes");
static_assert(offsetof(KilnRenderApi, outline_shape) == 160, "v5 mesh shapes are appended at 160");
static_assert(offsetof(KilnRenderApi, outline_shape_status) == 168, "v5 ends at 176 bytes");
static_assert(offsetof(KilnRenderApi, image_quad) == 176, "v6 image_quad and render textures are appended at 176");
static_assert(offsetof(KilnRenderApi, texture_status) == 240, "kiln.render v6 ends at 248 bytes");
static_assert(offsetof(KilnRenderApi, faces_create) == 248 && offsetof(KilnRenderApi, faces_status) == 296,
              "kiln.render v7 world faces are appended at 248 (v7 ends at 304 bytes)");
static_assert(offsetof(KilnRenderApi, gpu_frames) == 304, "kiln.render v8's GPU frame clock is appended at 304 (312 bytes)");
static_assert(offsetof(KilnRenderApi, surface_create) == 312 && offsetof(KilnRenderApi, surface_status) == 344,
              "scene surfaces (0.2.0-dev.33.3) are appended at 312");
static_assert(offsetof(KilnRenderApi, glow_set) == 352 && offsetof(KilnRenderApi, glow_status) == 376,
              "held-weapon mesh glow (0.2.0-dev.33.10) is appended at 352");
static_assert(offsetof(KilnRenderApi, overlay_image_create) == 384 && offsetof(KilnRenderApi, overlay_status) == 416,
              "whole-character overlays (1.0) are appended at 384");
static_assert(sizeof(KilnRenderOverlayLayer) == 64 && offsetof(KilnRenderOverlayLayer, image) == 8 &&
              offsetof(KilnRenderOverlayLayer, from) == 40 && offsetof(KilnRenderOverlayLayer, start_ms) == 48,
              "KilnRenderOverlayLayer is 64 bytes");
static_assert(sizeof(KilnRenderOverlayStatus) == 192 && offsetof(KilnRenderOverlayStatus, uploads) == 24 &&
                  offsetof(KilnRenderOverlayStatus, reason) == 32,
              "KilnRenderOverlayStatus is 192 bytes");
static_assert(offsetof(KilnRenderApi, model_colors_set) == 424 && offsetof(KilnRenderApi, model_colors_status) == 448,
              "model colours (0.2.0-dev.33.28) are appended at 424");
static_assert(offsetof(KilnRenderApi, texture_set_pixels) == 456 && offsetof(KilnRenderApi, texture_set_png) == 464 &&
              offsetof(KilnRenderApi, texture_reads) == 472,
              "the pixel upload (1.0, #440) is appended at 456 (480 bytes)");
static_assert(sizeof(KilnRenderProbe) == 168 && offsetof(KilnRenderApi, surface_probe) == 480 && offsetof(KilnRenderApi, stages_watch) == 496,
              "surface depth readings (1.0) are appended at 480");
static_assert(sizeof(KilnRenderMesh) == 144 && sizeof(KilnRenderMeshState) == 184 && sizeof(KilnRenderMeshVertex) == 36 &&
              offsetof(KilnRenderApi, mesh_draw) == 512 && offsetof(KilnRenderApi, mesh_read) == 520);
static_assert(sizeof(KilnRenderMaterial) == 184 && offsetof(KilnRenderApi, mesh_material) == 528 && offsetof(KilnRenderApi, texture_photo) == 536);
static_assert(sizeof(KilnRenderPhoto) == 48 && offsetof(KilnRenderApi, terrain_watch) == 544);
static_assert(sizeof(KilnTerrainRequest) == 40 && sizeof(KilnTerrainChunk) == 32 && sizeof(KilnTerrainSnapshot) == 336);
static_assert(offsetof(KilnRenderApi, terrain_read) == 552 && offsetof(KilnRenderApi, camera_photo) == 560);
static_assert(sizeof(KilnRenderOutlineColor) == 24 && sizeof(KilnRenderOutlineColors) == 184 && sizeof(KilnRenderOutlineCopy) == 176);
static_assert(offsetof(KilnRenderApi, outline_set_color) == 568 && offsetof(KilnRenderApi, outline_copy) == 592,
              "outline colours and copies (1.0) are appended at 568");
static_assert(sizeof(KilnRenderViews) == 288 && offsetof(KilnRenderViews, terrain_bytes) == 256 && offsetof(KilnRenderApi, view_room) == 600,
              "the room for a second view (1.0) is appended at 600");
static_assert(sizeof(KilnRenderWork) == 208 && offsetof(KilnRenderWork, detail) == 72 && offsetof(KilnRenderWork, pairs) == 200 && offsetof(KilnRenderApi, mesh_texture) == 608 &&
              offsetof(KilnRenderApi, work_read) == 624,
              "pictures on meshes and the cost of a frame (1.0) are appended at 608");
static_assert(sizeof(KilnRenderView) == 256 && offsetof(KilnRenderView, corners) == 40 && offsetof(KilnRenderView, features) == 176 &&
              offsetof(KilnRenderView, detail) == 216 && offsetof(KilnRenderView, content) == 232, "KilnRenderView is 256 bytes");
static_assert(sizeof(KilnRenderViewState) == 464 && offsetof(KilnRenderViewState, position) == 72 && offsetof(KilnRenderViewState, shift) == 128 &&
              offsetof(KilnRenderViewState, step_ms) == 144 && offsetof(KilnRenderViewState, detail) == 160 &&
              offsetof(KilnRenderViewState, content) == 360, "KilnRenderViewState is 464 bytes");
static_assert(offsetof(KilnRenderApi, view_set) == 632 && offsetof(KilnRenderApi, view_read) == 640 && sizeof(KilnRenderApi) == 648,
              "second views (1.0) are appended at 632");
static_assert(sizeof(KilnRenderMeshTexture) == 304 && offsetof(KilnRenderMeshTexture, view) == 48 &&
              offsetof(KilnRenderMeshTexture, detail) == 176, "KilnRenderMeshTexture is 304 bytes");
static_assert(sizeof(KilnCameraPhotoRequest) == 72 && sizeof(KilnCameraPhotoStamp) == 112 && sizeof(KilnCameraPhoto) == 352);
static_assert(sizeof(KilnRenderStages) == 160 && offsetof(KilnRenderApi, stages_read) == 504,
              "world frame watches follow the surface probes");
static_assert(sizeof(KilnRenderTextureReads) == 24 && offsetof(KilnRenderTextureReads, memory_bytes) == 16,
              "KilnRenderTextureReads is 24 bytes");
static_assert(sizeof(KilnRenderModelColors) == 56 && offsetof(KilnRenderModelColors, fade_ms) == 32 &&
              offsetof(KilnRenderModelColors, pulse_ms) == 44, "KilnRenderModelColors is 56 bytes");
static_assert(sizeof(KilnRenderModelDyes) == 68 && offsetof(KilnRenderModelDyes, dyes) == 56,
              "the optional model dyes follow the 56-byte model colour entry");
static_assert(sizeof(KilnRenderModelColorsStatus) == 192 && offsetof(KilnRenderModelColorsStatus, uploads) == 16 &&
              offsetof(KilnRenderModelColorsStatus, detail) == 32, "KilnRenderModelColorsStatus is 192 bytes");
static_assert(sizeof(KilnRenderGlow) == 32 && offsetof(KilnRenderGlow, intensity) == 12 &&
              offsetof(KilnRenderGlow, reserved) == 28, "KilnRenderGlow is 32 bytes");
static_assert(sizeof(KilnRenderGlowStatus) == 192 && offsetof(KilnRenderGlowStatus, uploads) == 24 &&
              offsetof(KilnRenderGlowStatus, detail) == 40, "KilnRenderGlowStatus is 192 bytes");
static_assert(offsetof(KilnRenderSurface, center) == 8 && offsetof(KilnRenderSurface, texture) == 64 &&
              offsetof(KilnRenderSurface, depth_mode) == 104 && offsetof(KilnRenderSurface, replaces) == 120 &&
              sizeof(KilnRenderSurface) == 128, "KilnRenderSurface is 128 bytes");
static_assert(offsetof(KilnRenderSurfaceInfo, frame) == 24 && sizeof(KilnRenderSurfaceInfo) == 160, "KilnRenderSurfaceInfo is 160 bytes");
static_assert(offsetof(KilnRenderSurfaceStatus, frames) == 24 && sizeof(KilnRenderSurfaceStatus) == 160,
              "KilnRenderSurfaceStatus is 160 bytes");
static_assert(offsetof(KilnRenderGpuFrames, next) == 8 && offsetof(KilnRenderGpuFrames, frames_in_flight) == 32 &&
              offsetof(KilnRenderGpuFrames, detail) == 40 && sizeof(KilnRenderGpuFrames) == 168,
              "KilnRenderGpuFrames is 168 bytes");
static_assert(sizeof(KilnRenderFace) == 40, "KilnRenderFace is 40 bytes");
static_assert(sizeof(KilnRenderRing) == sizeof(KilnRenderFace) && offsetof(KilnRenderRing, radius) == 12 &&
              offsetof(KilnRenderRing, rgba) == offsetof(KilnRenderFace, rgba), "KilnRenderRing takes a face's place");
static_assert(offsetof(KilnRenderFaceBatch, origin) == 8 && offsetof(KilnRenderFaceBatch, depth_mode) == 32 &&
              offsetof(KilnRenderFaceBatch, priority) == 48 && sizeof(KilnRenderFaceBatch) == 64, "KilnRenderFaceBatch is 64 bytes");
static_assert(offsetof(KilnRenderFaceInfo, frame) == 40 && offsetof(KilnRenderFaceInfo, detail) == 48 &&
              sizeof(KilnRenderFaceInfo) == 176, "KilnRenderFaceInfo is 176 bytes");
static_assert(offsetof(KilnRenderFacesStatus, depth_frames) == 40 && offsetof(KilnRenderFacesStatus, detail) == 56 &&
              offsetof(KilnRenderFacesStatus, depth_detail) == 184 && sizeof(KilnRenderFacesStatus) == 312,
              "KilnRenderFacesStatus is 312 bytes");
static_assert(sizeof(KilnRenderCapture) == 32, "KilnRenderCapture is 32 bytes");
static_assert(offsetof(KilnRenderTextureInfo, captures) == 32 && offsetof(KilnRenderTextureInfo, detail) == 48 &&
              sizeof(KilnRenderTextureInfo) == 176, "KilnRenderTextureInfo is 176 bytes");
static_assert(offsetof(KilnRenderTextureStatus, bytes) == 16 && offsetof(KilnRenderTextureStatus, detail) == 40 &&
              sizeof(KilnRenderTextureStatus) == 168, "KilnRenderTextureStatus is 168 bytes");
#endif

#ifdef __cplusplus
}
#endif
#endif
