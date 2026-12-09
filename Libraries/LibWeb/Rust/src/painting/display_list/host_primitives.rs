/*
 * Copyright (c) 2026-present, the Ladybird developers.
 *
 * SPDX-License-Identifier: BSD-2-Clause
 */

use super::builder::{for_each_command, inline_clips_of, inline_transform_of, read_command};
use super::commands::{
    ClipMode, ContextRef, DisplayListCommandType, DrawGlyphRun, DrawRepeatedDecodedImageFrame,
    DrawScaledDecodedImageFrame, FillRect, FillRectWithRoundedCorners, InlineClipKind, PaintLinearGradient,
    SpatialNodeIndex,
};
use super::nested_records::span_bytes;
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
    pub image: *const c_void,
    pub image_source: FloatRect,
    pub image_cropped: bool,
    pub gradient: bool,
    pub gradient_angle: f32,
    pub gradient_end_argb: u32,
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
) -> Option<(Option<FloatRect>, f32)> {
    let mut effect = context.effect;
    let mut opacity = 1.0;
    while !effect.is_none() {
        let node = tree.effect_nodes.get(effect.0 as usize)?;
        match &node.data {
            EffectNodeData::Effects(value) => opacity *= value.opacity,
            EffectNodeData::BackgroundColorAnimation => {}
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
        if data.mode != ClipMode::Intersect {
            return None;
        }
        let rect = translation(world, node.spatial)?.map_rect(data.rect);
        bounds = Some(bounds.map_or(rect, |outer| outer.intersected(rect)));
        clip = node.parent;
    }
    Some((bounds, opacity))
}

fn host_primitives(recording: &RecordingOutput, world: &WorldTransforms) -> Option<Vec<FfiHostPaintPrimitive>> {
    let tree = recording.visual_context_tree.as_ref()?;
    let notes = recording.record_notes.as_ref()?;
    let mut primitives = Vec::new();
    for run in &recording.display_list.command_runs {
        let start = run.offset as usize;
        for_each_command(
            &recording.display_list.bytes[start..start + run.size as usize],
            |header, offset, payload| {
                if header.command_type.is_compositor_metadata()
                    || header.command_type == DisplayListCommandType::PaintScrollBar
                {
                    return;
                }
                let primitive = (|| {
                    let mut transform = translation(world, run.context.spatial)?;
                    let (mut clip, opacity) = rectangular_clip(tree, world, run.context)?;
                    for inline in inline_clips_of(header, payload) {
                        if inline.kind == InlineClipKind::Path || inline.mode != ClipMode::Intersect {
                            return None;
                        }
                        let rect = transform.map_rect(inline.clip_rect_or_path_device_bounds);
                        clip = Some(clip.map_or(rect, |outer| outer.intersected(rect)));
                    }
                    if let Some(inline) = inline_transform_of(header, payload) {
                        if !inline.is_identity_or_translation() {
                            return None;
                        }
                        transform = transform.translated(inline.e(), inline.f());
                    }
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
                        image: std::ptr::null(),
                        image_source: FloatRect::default(),
                        image_cropped: false,
                        gradient: false,
                        gradient_angle: 0.0,
                        gradient_end_argb: 0,
                    };
                    let (bounds, color) = match header.command_type {
                        DisplayListCommandType::FillRect => {
                            let fill = read_command::<FillRect>(payload);
                            if fill.compositing_and_blending_operator
                                    != libgfx_rust::CompositingAndBlendingOperator::Normal
                            {
                                return None;
                            }
                            (fill.rect, fill.color)
                        }
                        DisplayListCommandType::FillRectWithRoundedCorners => {
                            let fill = read_command::<FillRectWithRoundedCorners>(payload);
                            let radius = fill.corner_radii.top_left.horizontal_radius;
                            if fill.corner_radii == CornerRadii::uniform(radius) {
                                result.radius = radius as f32;
                            }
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
                        DisplayListCommandType::DrawScaledDecodedImageFrame => {
                            let image = read_command::<DrawScaledDecodedImageFrame>(payload);
                            let frame = recording.resources.image_frames.get(&image.frame_id.0)?;
                            result.image = frame.as_raw();
                            result.image_source = image.src_rect.value;
                            result.image_cropped = image.src_rect.has_value;
                            result.bounds = transform.map_rect(image.dst_rect);
                            result.argb = with_opacity(Color(0xffffffff), opacity).0;
                            return Some(result);
                        }
                        DisplayListCommandType::DrawRepeatedDecodedImageFrame => {
                            let image = read_command::<DrawRepeatedDecodedImageFrame>(payload);
                            if image.repeat.x || image.repeat.y {
                                return None;
                            }
                            let frame = recording.resources.image_frames.get(&image.frame_id.0)?;
                            let image_clip = transform.map_rect(image.clip_rect.to_float());
                            result.clip = clip.map_or(image_clip, |outer| outer.intersected(image_clip));
                            result.clipped = true;
                            result.image = frame.as_raw();
                            result.bounds = transform.map_rect(image.dst_rect.to_float());
                            result.argb = with_opacity(Color(0xffffffff), opacity).0;
                            return Some(result);
                        }
                        DisplayListCommandType::PaintLinearGradient => {
                            let gradient = read_command::<PaintLinearGradient>(payload);
                            let stops = span_bytes(payload, gradient.color_stops.colors);
                            let first = u32::from_ne_bytes(stops.get(..4)?.try_into().ok()?);
                            let end = u32::from_ne_bytes(stops.get(stops.len().checked_sub(4)?..)?.try_into().ok()?);
                            result.gradient = true;
                            result.gradient_angle = gradient.gradient_angle;
                            result.gradient_end_argb = with_opacity(Color(end), opacity).0;
                            (gradient.gradient_rect, Color(first))
                        }
                        _ => return None,
                    };
                    result.bounds = transform.map_rect(bounds.to_float());
                    result.argb = with_opacity(color, opacity).0;
                    Some(result)
                })();
                if let Some(primitive) = primitive {
                    primitives.push(primitive);
                }
            },
        );
    }
    Some(primitives)
}

fn with_opacity(color: Color, opacity: f32) -> Color {
    Color((color.0 & 0x00ffffff) | ((((color.0 >> 24) as f32 * opacity).round() as u32) << 24))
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
