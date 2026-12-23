#!/usr/bin/env bash
set -e # exit on first error
set -u # exit on using unset variable--no-cache 

cwd=$(pwd)

setup_prerequisites() {
    sudo apt install -y docker-buildx docker-compose-v2 skopeo

    #sudo groupadd docker
    # if not in docker group, add user to docker group and change ownership of docker socket
    if ! groups $USER | grep -q "\bdocker\b"; then
        sudo usermod -aG docker $USER
        sudo chown root:docker /var/run/docker.sock
        sudo chown -R root:docker /var/run/dockerUSER
        echo "Group membership changes do not take effect in currently active sessions.  You must log out and log back in for the new group membership to take effect.  Please do so before running this script again."
    fi
}

setup_buildx() {
    builderName="majorsilence-builder"
    if docker buildx inspect "$builderName" >/dev/null 2>&1; then
        docker buildx use "$builderName"
    else
        docker buildx create --name "$builderName" --driver docker-container --use >/dev/null
    fi
    docker buildx inspect "$builderName" --bootstrap

    # The multi-arch images run apt for each architecture they build for, which needs
    # emulation. Say so before an hour of Wine builds rather than after it.
    local platform
    for platform in ${MULTI_ARCH//,/ }; do
        if ! docker buildx inspect "$builderName" | grep "Platforms:" | grep -qw "$platform"; then
            echo "This machine cannot build for $platform. Install its emulator and remove the builder, then run this again:" >&2
            echo "    docker run --privileged --rm tonistiigi/binfmt --install ${platform#linux/}" >&2
            echo "    docker buildx rm $builderName" >&2
            exit 1
        fi
    done
}

# Pushes <image>:<version>-<base> and <image>:<base>, and <image>:<release>-<base> when a
# release is given. The last three arguments are optional: the build context, the platforms
# (the builder's own when empty) and the release.
build_and_tag_image() {
    local dockerfile_name=$1
    local image_name=$2
    local base_image=$3
    local image_version=$4
    local build_args=$5
    local context=${6:-.}
    local platforms=${7:-}
    local release=${8:-}

    echo "build $image_name:$image_version-$base_image"  
    
    # Use a tag-free OCI layout directory; pass the tag separately in skopeo.
    local folder_name
    folder_name=$(echo "$image_name" | awk -F/ '{print $NF}')

    docker buildx build -f "$dockerfile_name" ${platforms:+--platform "$platforms"} --progress plain --provenance=true --sbom=true --output "type=oci,name=$image_name:$base_image,oci-mediatypes=true,compression=zstd,force-compression=true,tar=false,dest=$cwd/build/oci/$folder_name" "$context"

    echo "push $image_name image"
    #docker push $image_name:$base_image
    #docker push $image_name:$image_version-$base_image

    skopeo copy --all "oci:$cwd/build/oci/$folder_name:$base_image" "docker://docker.io/$image_name:$image_version-$base_image"
    skopeo copy --all "oci:$cwd/build/oci/$folder_name:$base_image" "docker://docker.io/$image_name:$base_image"   
    if [ -n "$release" ]; then
        skopeo copy --all "oci:$cwd/build/oci/$folder_name:$base_image" "docker://docker.io/$image_name:$release-$base_image"
    fi
}

# The rptengine worker is built from source. Take the source of the release being published,
# not of whatever is checked out, so its version is the one on the tag, as the API's is.
export_release_source() {
    local release=$1
    local destination=$2
    if ! git rev-parse -q --verify "refs/tags/v$release" >/dev/null; then
        echo "There is no tag v$release here. Run: git fetch --tags" >&2
        exit 1
    fi
    rm -rf "$destination"
    mkdir -p "$destination"
    # From the top of the repository: in a subfolder, git archive takes only what is under a
    # folder of the same name. Through a file, since a pipe would hide its failure.
    git -C "$(git rev-parse --show-toplevel)" archive -o "$destination.tar" "v$release:dotnet/Majorsilence.CrystalCmd.NetFrameworkServer"
    tar -xf "$destination.tar" -C "$destination"
    rm "$destination.tar"
}

# What the images without Wine are built for.
MULTI_ARCH="linux/amd64,linux/arm64"

#setup_prerequisites
setup_buildx

crystal_cmd_version=`cat VERSION_CRYSTALCMD`
rptengine_source="$cwd/build/rptengine-source"
export_release_source "$crystal_cmd_version" "$rptengine_source"

rm -rf $cwd/build/oci
mkdir -p $cwd/build/oci

version_alpline=`cat VERSION_WINE_ALPINE`
version=`cat VERSION_WINE`
build_and_tag_image "Dockerfile.wine.alpine" "majorsilence/dotnet_framework_wine" "alpine" "$version_alpline" "A_WINE_VERSION=$version_alpline"
build_and_tag_image "Dockerfile.wine.ubuntu" "majorsilence/dotnet_framework_wine" "ubuntu" "$version" "A_WINE_VERSION=$version"

build_and_tag_image "Dockerfile.crystalcmd.workeronly.alpine" "majorsilence/dotnet_framework_wine_crystalcmd_workeronly" "alpine" "$crystal_cmd_version-3" "A_CRYSTALCMD_VERSION=$crystal_cmd_version"
build_and_tag_image "Dockerfile.crystalcmd.workeronly.ubuntu" "majorsilence/dotnet_framework_wine_crystalcmd_workeronly" "ubuntu" "$crystal_cmd_version-3" "A_CRYSTALCMD_VERSION=$crystal_cmd_version"

# The Majorsilence.CrystalCmd.Testcontainers package runs these two by its own version, as
# <release>-ubuntu, so they carry that tag as well.
build_and_tag_image "Dockerfile.crystalcmd.apionly" "majorsilence/crystalcmd_apionly" "ubuntu" "$crystal_cmd_version-3" "A_CRYSTALCMD_VERSION=$crystal_cmd_version" "." "$MULTI_ARCH" "$crystal_cmd_version"
# The name the API image had before, for deployments that still pull it.
build_and_tag_image "Dockerfile.crystalcmd.apionly" "majorsilence/dotnet_framework_wine_crystalcmd_apionly" "ubuntu" "$crystal_cmd_version-3" "A_CRYSTALCMD_VERSION=$crystal_cmd_version" "." "$MULTI_ARCH"
build_and_tag_image "Dockerfile.crystalcmd.rptengine.workeronly" "majorsilence/crystalcmd_rptengine_workeronly" "ubuntu" "$crystal_cmd_version-3" "" "$rptengine_source" "$MULTI_ARCH" "$crystal_cmd_version"
