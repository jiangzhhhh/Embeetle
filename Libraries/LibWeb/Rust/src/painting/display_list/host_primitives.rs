/*
 * Copyright (c) 2026-present, the Ladybird developers.
 *
 * SPDX-License-Identifier: BSD-2-Clause
 */

use super::builder::{for_each_command, inline_clips_of, inline_transform_of, read_command};
use super::commands::{
    ClipMode, ContextRef, DisplayListCommandType, DrawGlyphRun, FillRect, FillRectWithRoundedCorners, SpatialNodeIndex,
};
use crate::layout::node_data::NodeSlotId;
use crate::painting::record::RecordingOutput;
use crate::painting::visual_context::{
    ClipNodeData, EffectNodeData, IncludeVisualViewportTransform, VisualContextTree, WorldTransforms,
};
use crate::render_state::{BegunRead, DocumentHost};
use libgfx_rust::{Color, CornerRadii, FloatRect, GlyphRunOrientation};
use std::ffi::c_void;

#[repr(C)]
pub struct FfiHostPaintPrimitive {
    pub owner: NodeSlotId,
    pub bounds: FloatRect,
    pub clip: FloatRect,
    pub clipped: bool,
    pub argb: u32,
    pub radius: f32,
    pub text: *const u8,
    pub text_length: usize,
    pub font: *const c_void,
}

fn translation(world: &WorldTransforms, space: SpatialNodeIndex) -> Option<libgfx_rust::AffineTransform> {
    let matrix = world.to_viewport_matrix(space, IncludeVisualViewportTransform::Yes);
    let affine = matrix.extract_2d_affine();
    (matrix.is_2d_affine() && affine.is_identity_or_translation()).then_some(affine)
}

fn rectangular_clip(
    tree: &VisualContextTree,
    world: &WorldTransforms,
    context: ContextRef,
) -> Option<Option<FloatRect>> {
    let mut effect = context.effect;
    while !effect.is_none() {
        let node = tree.effect_nodes.get(effect.0 as usize)?;
        match &node.data {
            EffectNodeData::Effects(value) if !value.needs_layer() => {}
            _ => return None,
        };
        effect = node.parent;
    }
    let mut clip = context.clip;
    let mut bounds: Option<FloatRect> = None;
    while !clip.is_none() {
        let node = tree.clip_nodes.get(clip.0 as usize)?;
        let ClipNodeData::Rect(data) = &node.data else {
            return None;
        };
        if data.mode != ClipMode::Intersect || data.corner_radii.has_any_radius() {
            return None;
        }
        let rect = translation(world, node.spatial)?.map_rect(data.rect);
        bounds = Some(bounds.map_or(rect, |outer| outer.intersected(rect)));
        clip = node.parent;
    }
    Some(bounds)
}

fn host_primitives(recording: &RecordingOutput, world: &WorldTransforms) -> Option<Vec<FfiHostPaintPrimitive>> {
    let tree = recording.visual_context_tree.as_ref()?;
    let notes = recording.record_notes.as_ref()?;
    let mut primitives = Vec::new();
    for run in &recording.display_list.command_runs {
        let start = run.offset as usize;
        let mut supported = true;
        for_each_command(
            &recording.display_list.bytes[start..start + run.size as usize],
            |header, offset, payload| {
                if !supported
                    || header.command_type.is_compositor_metadata()
                    || header.command_type == DisplayListCommandType::PaintScrollBar
                {
                    return;
                }
                let primitive = (|| {
                    if inline_transform_of(header, payload).is_some()
                        || inline_clips_of(header, payload).next().is_some()
                    {
                        return None;
                    }
                    let transform = translation(world, run.context.spatial)?;
                    let clip = rectangular_clip(tree, world, run.context)?;
                    let owner = notes
                        .origin_at(run.offset + offset as u32)
                        .map_or(NodeSlotId::INVALID, |origin| origin.owner);
                    let mut result = FfiHostPaintPrimitive {
                        owner,
                        bounds: FloatRect::default(),
                        clip: clip.unwrap_or_default(),
                        clipped: clip.is_some(),
                        argb: Color::TRANSPARENT.0,
                        radius: 0.0,
                        text: std::ptr::null(),
                        text_length: 0,
                        font: std::ptr::null(),
                    };
                    let (bounds, color) = match header.command_type {
                        DisplayListCommandType::FillRect => {
                            let fill = read_command::<FillRect>(payload);
                            if !fill.background_color_animation_effect.is_none()
                                || fill.compositing_and_blending_operator
                                    != libgfx_rust::CompositingAndBlendingOperator::Normal
                            {
                                return None;
                            }
                            (fill.rect, fill.color)
                        }
                        DisplayListCommandType::FillRectWithRoundedCorners => {
                            let fill = read_command::<FillRectWithRoundedCorners>(payload);
                            let radius = fill.corner_radii.top_left.horizontal_radius;
                            if !fill.background_color_animation_effect.is_none()
                                || fill.corner_radii != CornerRadii::uniform(radius)
                            {
                                return None;
                            }
                            result.radius = radius as f32;
                            (fill.rect, fill.color)
                        }
                        DisplayListCommandType::DrawGlyphRun => {
                            let glyphs = read_command::<DrawGlyphRun>(payload);
                            if glyphs.stroke_width != 0.0
                                || glyphs.scale != 1.0
                                || glyphs.orientation != GlyphRunOrientation::Horizontal
                            {
                                return None;
                            }
                            let text = notes.glyph_run_text_at(run.offset + offset as u32)?;
                            let font = recording.resources.fonts.get(&glyphs.font_id.0)?;
                            result.text = text.as_ptr();
                            result.text_length = text.len();
                            result.font = font.as_raw();
                            (glyphs.rect, glyphs.color)
                        }
                        _ => return None,
                    };
                    result.bounds = transform.map_rect(bounds.to_float());
                    result.argb = color.0;
                    Some(result)
                })();
                if let Some(primitive) = primitive {
                    primitives.push(primitive);
                } else {
                    supported = false;
                }
            },
        );
        if !supported {
            return None;
        }
    }
    Some(primitives)
}

/// # Safety
///
/// `host` 和 `read` 必须来自主线程上的活动文档。回调只能在返回前借用图元及其资源。
#[unsafe(no_mangle)]
pub unsafe extern "C" fn painting_visit_host_primitives(
    host: &DocumentHost,
    read: &BegunRead,
    context: *mut c_void,
    visit: extern "C" fn(*mut c_void, &FfiHostPaintPrimitive),
) -> bool {
    let recording =
        crate::painting::ffi::read_arena(host, read, (), |arena, ()| arena.paint_state().last_recording.clone());
    let Some(recording) = recording else {
        return false;
    };
    let Some(tree) = &recording.visual_context_tree else {
        return false;
    };
    let scroll = host.scroll_state();
    let world = WorldTransforms::new(tree, scroll.device_offsets(), None);
    let Some(primitives) = host_primitives(&recording, &world) else {
        return false;
    };
    for primitive in primitives {
        visit(context, &primitive);
    }
    true
}
