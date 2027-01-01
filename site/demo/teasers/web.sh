#!/usr/bin/env bash
# Puts a finished teaser on the site, for DemoVideo.astro:   web.sh <teaser> <seconds of the poster frame>
# Both cuts with captions, an MP4 for Safari and a poster, and the preview picture for shared links (1200x630, without the
# caption band). A film goes public with the next deploy after this is merged.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd); teaser=${1:?usage: web.sh <teaser> <seconds>}; at=${2:?seconds of the poster frame}
public=$here/../../public
for format in wide tall; do
	from=$here/out/$teaser-$format/out/$teaser-$format; to=$public/videos/$teaser; [ $format = wide ] || to+=-tall
	# Some players refuse the full colour range that ffmpeg 8 can hand on from a take: both files are in the usual one (tv).
	range=$(ffprobe -v error -select_streams v:0 -show_entries stream=color_range -of csv=p=0 "$from.webm"); [ "$range" = pc ] || range=tv
	usual=(-vf "scale=in_range=$range:out_range=tv,format=yuv420p" -color_range tv)
	if [ "$range" = tv ]; then cp "$from.webm" "$to.webm"; else
		ffmpeg -v error -y -i "$from.webm" "${usual[@]}" -c:v libvpx-vp9 -crf 28 -b:v 0 -deadline good -cpu-used 2 -row-mt 1 -threads 4 -c:a copy "$to.webm"
	fi
	cp "$from.vtt" "$to.vtt"
	ffmpeg -v error -y -threads 2 -i "$from.webm" "${usual[@]}" -c:v libx264 -threads 2 -preset medium -crf 23 -c:a aac -b:a 128k -movflags +faststart "$to.mp4"
	ffmpeg -v error -y -ss "$at" -i "$from.webm" -frames:v 1 -c:v libwebp -quality 82 "$to-poster.webp"
done
ffmpeg -v error -y -ss "$at" -i "$here/out/$teaser-wide/out/$teaser-wide.webm" -frames:v 1 -vf 'scale=1200:-1,crop=1200:630:0:0' "$public/og-$teaser.png"
