// Makes the files of tests/data/exr with the C++ library OpenEXR (libopenexr-dev):
//   g++ -I/usr/include/OpenEXR -I/usr/include/Imath make-exr.cpp -lOpenEXR -lImath -lIex -o make-exr && ./make-exr FOLDER [all]
// "all" writes every combination of compression, pixel type and layout, for a comparison that is too large for the repository.
#include <ImfChannelList.h>
#include <ImfDeepFrameBuffer.h>
#include <ImfDeepScanLineOutputFile.h>
#include <ImfFrameBuffer.h>
#include <ImfHeader.h>
#include <ImfInputFile.h>
#include <ImfMultiPartOutputFile.h>
#include <ImfOutputFile.h>
#include <ImfOutputPart.h>
#include <ImfPartType.h>
#include <ImfStringAttribute.h>
#include <ImfTiledOutputFile.h>
#include <half.h>
#include <cmath>
#include <cstring>
#include <string>
#include <vector>
using namespace Imf;
using namespace Imath;

static std::string folder;
static const char *names[] = {"none", "rle", "zips", "zip", "piz", "pxr24", "b44", "b44a", "dwaa", "dwab"};

struct Channel_ { std::string name; PixelType type; int xs, ys; bool linear; };

// A smooth surface with an edge, some noise, a flat part and values out of range.
static float value(int c, int x, int y)
{
    unsigned h = (x * 73856093u) ^ (y * 19349663u) ^ (c * 83492791u);
    h = (h ^ (h >> 13)) * 1274126177u;
    float noise = ((h >> 8) & 1023) / 1023.f;
    if (x > 24 && y < 9) return c * 0.25f;
    if (x < 3 && y == 5) return -2.5f * noise;
    if (x == 7 && y == 11) return 300.f * noise;
    return 0.5f + 0.4f * std::sin(x * 0.21f + c) * std::cos(y * 0.17f) + 0.02f * noise;
}

struct Pixels
{
    std::vector<std::vector<char>> data;
    FrameBuffer frame;
    Pixels(const std::vector<Channel_> &channels, const Box2i &w)
    {
        int width = w.max.x - w.min.x + 1, height = w.max.y - w.min.y + 1;
        data.resize(channels.size());
        for (size_t c = 0; c < channels.size(); c++)
        {
            const Channel_ &ch = channels[c];
            int size = ch.type == HALF ? 2 : 4, cw = width / ch.xs, chh = height / ch.ys;
            data[c].resize(size * cw * chh);
            for (int y = 0; y < chh; y++)
                for (int x = 0; x < cw; x++)
                {
                    float v = value(int(c), x * ch.xs, y * ch.ys);
                    char *p = &data[c][size * (y * cw + x)];
                    if (ch.type == HALF) { half h(v); memcpy(p, &h, 2); }
                    else if (ch.type == FLOAT) memcpy(p, &v, 4);
                    else { unsigned u = unsigned(std::fabs(v) * 1000); memcpy(p, &u, 4); }
                }
            frame.insert(ch.name, Slice(ch.type, &data[c][0] - size * (w.min.y / ch.ys * cw + w.min.x / ch.xs), size, size * cw, ch.xs, ch.ys));
        }
    }
};

static Header header(const std::vector<Channel_> &channels, Box2i w, int compression, LineOrder order = INCREASING_Y)
{
    Header h(Box2i(V2i(0, 0), V2i(99, 79)), w, 1, V2f(0, 0), 1, order, Compression(compression));
    for (auto &c : channels) h.channels().insert(c.name, Channel(c.type, c.xs, c.ys, c.linear));
    return h;
}

static void lines(const std::string &name, const std::vector<Channel_> &channels, Box2i w, int compression, LineOrder order = INCREASING_Y)
{
    Pixels p(channels, w);
    OutputFile f((folder + "/" + name + ".exr").c_str(), header(channels, w, compression, order));
    f.setFrameBuffer(p.frame);
    f.writePixels(w.max.y - w.min.y + 1);
}

static void tiles(const std::string &name, const std::vector<Channel_> &channels, Box2i w, int compression, int tw, int th, LevelMode mode = ONE_LEVEL, LineOrder order = INCREASING_Y)
{
    Pixels p(channels, w);
    Header h = header(channels, w, compression, order);
    h.setTileDescription(TileDescription(tw, th, mode));
    TiledOutputFile f((folder + "/" + name + ".exr").c_str(), h);
    f.setFrameBuffer(p.frame);
    if (order == RANDOM_Y) for (int y = f.numYTiles() - 1; y >= 0; y--) for (int x = f.numXTiles() - 1; x >= 0; x--) f.writeTile(x, y);
    else for (int l = 0; l < f.numLevels(); l++) f.writeTiles(0, f.numXTiles(l) - 1, 0, f.numYTiles(l) - 1, l);
}

// What the library decodes, stored without loss: the C library of the original cannot read DWA.
static void decoded(const std::string &name)
{
    InputFile in((folder + "/" + name + ".exr").c_str());
    const Header &h = in.header();
    Box2i w = h.dataWindow();
    std::vector<Channel_> channels;
    for (auto i = h.channels().begin(); i != h.channels().end(); ++i) channels.push_back({i.name(), i.channel().type, i.channel().xSampling, i.channel().ySampling, i.channel().pLinear});
    Pixels p(channels, w);
    in.setFrameBuffer(p.frame);
    in.readPixels(w.min.y, w.max.y);
    OutputFile out((folder + "/" + name + "-decoded.exr").c_str(), header(channels, w, 4));
    out.setFrameBuffer(p.frame);
    out.writePixels(w.max.y - w.min.y + 1);
}

int main(int argc, char **argv)
{
    folder = argv[1];
    Box2i w(V2i(0, 0), V2i(36, 28)), even(V2i(0, 0), V2i(37, 27));
    std::vector<Channel_> rgb = {{"R", HALF, 1, 1, false}, {"G", HALF, 1, 1, false}, {"B", HALF, 1, 1, false}}, rgba = rgb, real = rgb, mixed;
    rgba.push_back({"A", HALF, 1, 1, false});
    for (auto &c : real) c.type = FLOAT;
    mixed = {{"R", HALF, 1, 1, false}, {"G", FLOAT, 1, 1, true}, {"B", FLOAT, 1, 1, false}, {"A", HALF, 1, 1, true}, {"Z", FLOAT, 1, 1, false}, {"mask", HALF, 1, 1, true}};
    std::vector<Channel_> luma = {{"Y", HALF, 1, 1, false}, {"RY", HALF, 2, 2, true}, {"BY", HALF, 2, 2, true}, {"A", FLOAT, 1, 1, false}};
    std::vector<Channel_> odd = {{"R", FLOAT, 2, 1, false}, {"G", HALF, 1, 2, false}, {"B", HALF, 2, 4, false}};
    std::vector<Channel_> layer = {{"left.R", HALF, 1, 1, false}, {"left.G", HALF, 1, 1, false}, {"left.B", HALF, 1, 1, false}};
    std::vector<Channel_> gray = {{"Y", FLOAT, 1, 1, false}}, alpha = {{"A", FLOAT, 1, 1, false}}, depth = {{"Z", FLOAT, 1, 1, false}};
    std::vector<Channel_> number = {{"R", HALF, 1, 1, false}, {"id", UINT, 1, 1, false}};
    if (argc > 2)
        for (int c = 0; c < 10; c++)
        {
            std::string n = std::string("-") + names[c];
            Box2i moved(V2i(-6, 10), V2i(30, 45)), low(V2i(4, -8), V2i(41, 27));
            lines("rgb" + n, rgb, w, c); lines("rgba" + n, rgba, w, c); lines("real" + n, real, w, c); lines("mixed" + n, mixed, w, c);
            lines("luma" + n, luma, even, c); lines("odd" + n, odd, even, c); lines("layer" + n, layer, w, c); lines("gray" + n, gray, w, c);
            lines("alpha" + n, alpha, w, c); lines("depth" + n, depth, w, c); lines("number" + n, number, w, c);
            lines("moved" + n, mixed, moved, c); lines("low" + n, luma, low, c); lines("low-odd" + n, odd, low, c); lines("down" + n, rgba, w, c, DECREASING_Y);
            tiles("tiles" + n, rgba, w, c, 16, 16); tiles("tiles-mixed" + n, mixed, moved, c, 13, 10); tiles("tiles-large" + n, real, w, c, 64, 64);
            tiles("tiles-random" + n, mixed, w, c, 9, 32, ONE_LEVEL, RANDOM_Y);
        }
    for (int c = 0; c < 10; c++) lines(std::string("mixed-") + names[c], mixed, w, c);
    lines("luma-none", luma, even, 0);
    lines("luma-piz", luma, even, 4);
    lines("luma-dwaa", luma, even, 8);
    lines("odd-pxr24", odd, even, 5);
    lines("odd-b44", odd, even, 6);
    lines("rgba-dwaa", rgba, w, 8);
    for (auto n : {"mixed-dwaa", "mixed-dwab", "luma-dwaa", "rgba-dwaa"}) decoded(n);
    lines("rgba-none", rgba, w, 0);
    lines("layer", layer, w, 3);
    lines("gray", gray, w, 2);
    lines("alpha", alpha, w, 1);
    lines("depth", depth, w, 5);
    lines("number", number, w, 3);
    lines("moved", mixed, Box2i(V2i(-6, 10), V2i(30, 45)), 4);
    lines("low-luma", luma, Box2i(V2i(4, -8), V2i(41, 27)), 0);
    lines("down", rgba, w, 3, DECREASING_Y);
    lines("column", rgb, Box2i(V2i(0, 0), V2i(0, 5)), 0);
    tiles("tiles-piz", rgba, w, 4, 16, 16);
    tiles("tiles-b44a", mixed, Box2i(V2i(-6, 10), V2i(30, 45)), 7, 13, 10);
    tiles("tiles-random", rgba, w, 3, 9, 32, ONE_LEVEL, RANDOM_Y);
    tiles("tiles-levels", rgb, w, 3, 16, 16, MIPMAP_LEVELS);
    {
        std::vector<Header> h = {header(rgba, w, 3), header(real, Box2i(V2i(0, 0), V2i(20, 9)), 4)};
        h[0].setName("first"); h[1].setName("second");
        for (auto &x : h) x.setType(SCANLINEIMAGE);
        MultiPartOutputFile f((folder + "/parts.exr").c_str(), &h[0], 2);
        Pixels a(rgba, w), b(real, h[1].dataWindow());
        OutputPart p(f, 0), q(f, 1);
        p.setFrameBuffer(a.frame); p.writePixels(29);
        q.setFrameBuffer(b.frame); q.writePixels(10);
    }
    {
        Header h = header(alpha, Box2i(V2i(0, 0), V2i(7, 3)), 2);
        h.setType(DEEPSCANLINE);
        std::vector<unsigned> counts(32);
        std::vector<std::vector<float>> samples(32);
        std::vector<char *> pointers(32);
        for (int i = 0; i < 32; i++) { counts[i] = i % 3; samples[i].assign(3, i * 0.1f); pointers[i] = (char *)&samples[i][0]; }
        DeepFrameBuffer b;
        b.insertSampleCountSlice(Slice(UINT, (char *)&counts[0], 4, 32));
        b.insert("A", DeepSlice(FLOAT, (char *)&pointers[0], 8, 64, 4));
        DeepScanLineOutputFile f((folder + "/deep.exr").c_str(), h);
        f.setFrameBuffer(b); f.writePixels(4);
    }
}
