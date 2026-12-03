$sources = [ordered]@{
    libogg = [pscustomobject]@{
        FileName = 'libogg-1.3.5.tar.xz'
        SourceDirectory = 'libogg-1.3.5'
        Url = 'https://downloads.xiph.org/releases/ogg/libogg-1.3.5.tar.xz'
        Sha256 = 'c4d91be36fc8e54deae7575241e03f4211eb102afb3fc0775fbbc1b740016705'
    }
    libvorbis = [pscustomobject]@{
        FileName = 'libvorbis-1.3.7.tar.xz'
        SourceDirectory = 'libvorbis-1.3.7'
        Url = 'https://downloads.xiph.org/releases/vorbis/libvorbis-1.3.7.tar.xz'
        Sha256 = 'b33cc4934322bcbf6efcbacf49e3ca01aadbea4114ec9589d1b1e9d20f72954b'
    }
    opus = [pscustomobject]@{
        FileName = 'opus-1.4.tar.gz'
        SourceDirectory = 'opus-1.4'
        Url = 'https://downloads.xiph.org/releases/opus/opus-1.4.tar.gz'
        Sha256 = 'c9b32b4253be5ae63d1ff16eea06b94b5f0f2951b7a02aceef58e3a3ce49c51f'
    }
    flac = [pscustomobject]@{
        FileName = 'flac-1.4.2.tar.xz'
        SourceDirectory = 'flac-1.4.2'
        Url = 'https://downloads.xiph.org/releases/flac/flac-1.4.2.tar.xz'
        Sha256 = 'e322d58a1f48d23d9dd38f432672865f6f79e73a6f9cc5a5f57fcaa83eb5a8e4'
    }
    libsndfile = [pscustomobject]@{
        FileName = 'libsndfile-1.2.2.tar.xz'
        SourceDirectory = 'libsndfile-1.2.2'
        Url = 'https://github.com/libsndfile/libsndfile/releases/download/1.2.2/libsndfile-1.2.2.tar.xz'
        Sha256 = '3799ca9924d3125038880367bf1468e53a1b7e3686a934f098b7e1d286cdb80e'
    }
}

$managedLicenseSources = [ordered]@{
    NetMQ = [pscustomobject]@{
        FileName = 'NetMQ-4.0.4.5-COPYING.LESSER'
        Url = 'https://raw.githubusercontent.com/zeromq/netmq/42ac47eb11b02cadaa77fff1c8b3c5edabfc924f/COPYING.LESSER'
        Sha256 = '5c435f899811e8e93e055a4dfaa0782fdd1f6b1e67a1f695a23eb610b74e9e57'
    }
    NetMQSource = [pscustomobject]@{
        FileName = 'NetMQ-42ac47eb11b02cadaa77fff1c8b3c5edabfc924f-source.tar.gz'
        Url = 'https://codeload.github.com/zeromq/netmq/tar.gz/42ac47eb11b02cadaa77fff1c8b3c5edabfc924f'
        Sha256 = '74dafb8e6e69b270a9e0cc6e892ca49cb746b0cace8b283808fa673cc4b94617'
    }
    Mpl20 = [pscustomobject]@{
        FileName = 'MPL-2.0.txt'
        Url = 'https://raw.githubusercontent.com/somdoron/AsyncIO/0b0cf4c65b049b2e483b172e530f4db970db25e4/LICENSE.md'
        Sha256 = 'af175b9d96ee93c21a036152e1b905b0b95304d4ae8c2c921c7609100ba8df7e'
    }
    SQLitePclRawLicense = [pscustomobject]@{
        FileName = 'SQLitePCLRaw-3.0.5-LICENSE.txt'
        Url = 'https://raw.githubusercontent.com/ericsink/SQLitePCL.raw/ed046114d5a30534e13294d94d78eb73de896ad4/LICENSE.TXT'
        Sha256 = 'cfc7749b96f63bd31c3c42b5c471bf756814053e847c10f3eb003417bc523d30'
    }
    SQLitePclRawNotice = [pscustomobject]@{
        FileName = 'SQLitePCLRaw-3.0.5-NOTICE.txt'
        Url = 'https://raw.githubusercontent.com/ericsink/SQLitePCL.raw/ed046114d5a30534e13294d94d78eb73de896ad4/NOTICE.TXT'
        Sha256 = '5a1ab2f670f86dd2f8d42e40a8459cc278ca6d5225a7e2a5fa3ea0184396a6d9'
    }
}

$soxrSourcePath = Join-Path $repositoryRoot 'third_party\libsoxr\soxr-a66f3ee-source.zip'
$soxrSourceSha256 = 'd43f523965810ab91337d86da2ecbffaaeda0001609e48a14bb1fcc8e864d4d2'
