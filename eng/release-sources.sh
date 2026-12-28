#!/usr/bin/env bash
# 两站的 Source code 由 refs/tags/<版本> 生成，不是可上传的 Release 附件。
set -euo pipefail
export GIT_TERMINAL_PROMPT=0
mode=$1 tag=$2 commit=$3 repo=$4
[[ $tag =~ ^v[0-9]+\.[0-9]+\.[0-9]+(\.[0-9]+)?$ && $commit =~ ^[0-9a-f]{40}$ ]]
[[ $(git rev-parse HEAD) == "$commit" ]]
ref="refs/tags/$tag"

# 轻量标签直接指向提交；附注标签的原对象用于并发保护，^{} 才是源码提交。
refs=$(git ls-remote "$repo" refs/heads/master "$ref" "$ref^{}")
lookup() { awk -v key="$1" '$2 == key {print $1}' <<< "$refs"; }
object=$(lookup "$ref")
target=$(lookup "$ref^{}")
target=${target:-$object}

if [[ $mode == sync ]]; then
  if [[ $(lookup refs/heads/master) != "$commit" ]]; then
    echo "master has changed; start a new release instead of publishing $commit." >&2
    exit 1
  fi
  if [[ -z $object ]]; then
    echo "$tag will be created by the release publisher at $commit." >&2
  elif [[ $target == "$commit" ]]; then
    echo "$tag already points to $commit." >&2
  else
    # 保留旧对象以便回滚。仅允许替换刚读取到的这个标签，绝不删除标签或强推分支。
    git fetch --quiet --depth=1 --no-tags "$repo" "$ref" >&2
    [[ $(git rev-parse FETCH_HEAD) == "$object" ]]
    git -c push.followTags=false push --force-with-lease="$ref:$object" origin "$commit:$ref" >&2
    echo "$tag: $target -> $commit" >&2
    printf '%s\n' "$object"
  fi
  exit 0
fi

[[ $mode == verify && $target == "$commit" ]] || {
  echo "$tag: expected $commit, found ${target:-missing}." >&2
  exit 1
}

# Git 在 ZIP 末尾的归档注释和 tar 的全局 PAX 头中记录提交。直接检查用户下载的两个文件。
tmp=$(mktemp -d)
trap 'rm -f "$tmp/source.zip" "$tmp/source.tar.gz" "$tmp/source.tar"; rmdir "$tmp"' EXIT
for suffix in zip tar.gz; do
  url="$repo/archive/refs/tags/$tag.$suffix"
  for try in 1 2 3 4 5; do
    if curl -fsSL --max-time 60 "$url" -o "$tmp/source.$suffix"; then
      if [[ $suffix == zip ]]; then
        actual=$(tail -c 40 "$tmp/source.zip")
      else
        gzip -dc "$tmp/source.tar.gz" > "$tmp/source.tar"
        actual=$(git get-tar-commit-id < "$tmp/source.tar")
      fi
      if [[ $actual == "$commit" ]]; then
        echo "Source code ($suffix): $commit OK"
        break
      fi
    fi
    echo "Waiting for $url at $commit ($try/5)" >&2
    [[ $try -lt 5 ]] || exit 1
    sleep 5
  done
done
