#!/usr/bin/env bash
# Puts a finished teaser on the site, for DemoVideo.astro:   web.sh <teaser> <seconds of the poster frame>
# Both cuts with captions, an MP4 for Safari and a poster, and the preview picture for shared links (1200x630, without the
# caption band). A film goes public with the next deploy after this is merged.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd); teaser=${1:?usage: web.sh <teaser> <seconds>}; at=${2:?seconds of the poster frame}
public=$here/../../public
for format in wide tall; do
	from=$here/out/$teaser-$format/out/$teaser-$format; to=$public/videos/$teaser; [ $format = wide ] || to+=-tall
	cp "$from.webm" "$to.webm"; cp "$from.vtt" "$to.vtt"
	ffmpeg -v error -y -threads 2 -i "$from.webm" -c:v libx264 -threads 2 -preset medium -crf 23 -pix_fmt yuv420p -c:a aac -b:a 128k -movflags +faststart "$to.mp4"
	ffmpeg -v error -y -ss "$at" -i "$from.webm" -frames:v 1 -c:v libwebp -quality 82 "$to-poster.webp"
done
ffmpeg -v error -y -ss "$at" -i "$here/out/$teaser-wide/out/$teaser-wide.webm" -frames:v 1 -vf 'scale=1200:-1,crop=1200:630:0:0' "$public/og-$teaser.png"
