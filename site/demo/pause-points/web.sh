#!/usr/bin/env bash
# Puts the finished film on the site, for DemoVideo.astro:   web.sh <seconds of the poster frame>
# The film with its captions, chapters (chapters.json names them; they start where their line does), an MP4 for Safari and a
# poster. It goes public with the next deploy after this is merged.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd); at=${1:?seconds of the poster frame}; name=testwalk-pause-points; from=$here/out/$name; to=$here/../../public/videos/$name
# Some players refuse the full colour range that ffmpeg 8 can hand on from a take: both files are in the usual one (tv).
range=$(ffprobe -v error -select_streams v:0 -show_entries stream=color_range -of csv=p=0 "$from.webm"); [ "$range" = pc ] || range=tv
usual=(-vf "scale=in_range=$range:out_range=tv,format=yuv420p" -color_range tv)
if [ "$range" = tv ]; then cp "$from.webm" "$to.webm"; else
	ffmpeg -v error -y -i "$from.webm" "${usual[@]}" -c:v libvpx-vp9 -crf 28 -b:v 0 -deadline good -cpu-used 2 -row-mt 1 -threads 4 -c:a copy "$to.webm"
fi
cp "$from.vtt" "$to.vtt"
ffmpeg -v error -y -threads 2 -i "$from.webm" "${usual[@]}" -c:v libx264 -threads 2 -preset medium -crf 23 -c:a aac -b:a 128k -movflags +faststart "$to.mp4"
ffmpeg -v error -y -ss "$at" -i "$from.webm" -frames:v 1 -c:v libwebp -quality 82 "$to-poster.webp"
node - "$from.timing.txt" "$here/chapters.json" "$to.chapters.vtt" <<'JS'
const fs = require('fs'), [, , timing, names, out] = process.argv, text = fs.readFileSync(timing, 'utf8');
const end = Number(text.match(/· ([\d.]+)s/)[1]), clock = (t) => `00:${String(Math.floor(t / 60)).padStart(2, '0')}:${(t % 60).toFixed(3).padStart(6, '0')}`;
const spans = Object.entries(JSON.parse(fs.readFileSync(names, 'utf8'))).map(([id, name], i) => ({name, s: i ? Number(text.match(new RegExp(`^  ${id} +([\\d.]+)-`, 'm'))[1]) : 0}));
fs.writeFileSync(out, `WEBVTT\n\n${spans.map(({name, s}, i) => `${clock(s)} --> ${clock(spans[i + 1]?.s ?? end)}\n${name}\n`).join('\n')}`);
JS
