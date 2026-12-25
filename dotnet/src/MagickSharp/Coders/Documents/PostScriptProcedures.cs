namespace MagickSharp.Coders.Documents;

/// <summary>The PostScript procedures that the writers put in front of the image data, word for word those of ps.c, ps2.c and ps3.c.</summary>
internal static class PostScriptProcedures
{
    /// <summary>Up to the definitions for the label.</summary>
    public const string Level1Prolog = """
        %%BeginProlog
        %
        % Display a color image.  The image is displayed in color on
        % Postscript viewers or printers that support color, otherwise
        % it is displayed as grayscale.
        %
        /DirectClassPacket
        {
          %
          % Get a DirectClass packet.
          %
          % Parameters:
          %   red.
          %   green.
          %   blue.
          %   length: number of pixels minus one of this color (optional).
          %
          currentfile color_packet readhexstring pop pop
          compression 0 eq
          {
            /number_pixels 3 def
          }
          {
            currentfile byte readhexstring pop 0 get
            /number_pixels exch 1 add 3 mul def
          } ifelse
          0 3 number_pixels 1 sub
          {
            pixels exch color_packet putinterval
          } for
          pixels 0 number_pixels getinterval
        } bind def

        /DirectClassImage
        {
          %
          % Display a DirectClass image.
          %
          systemdict /colorimage known
          {
            columns rows 8
            [
              columns 0 0
              rows neg 0 rows
            ]
            { DirectClassPacket } false 3 colorimage
          }
          {
            %
            % No colorimage operator;  convert to grayscale.
            %
            columns rows 8
            [
              columns 0 0
              rows neg 0 rows
            ]
            { GrayDirectClassPacket } image
          } ifelse
        } bind def

        /GrayDirectClassPacket
        {
          %
          % Get a DirectClass packet;  convert to grayscale.
          %
          % Parameters:
          %   red
          %   green
          %   blue
          %   length: number of pixels minus one of this color (optional).
          %
          currentfile color_packet readhexstring pop pop
          color_packet 0 get 0.299 mul
          color_packet 1 get 0.587 mul add
          color_packet 2 get 0.114 mul add
          cvi
          /gray_packet exch def
          compression 0 eq
          {
            /number_pixels 1 def
          }
          {
            currentfile byte readhexstring pop 0 get
            /number_pixels exch 1 add def
          } ifelse
          0 1 number_pixels 1 sub
          {
            pixels exch gray_packet put
          } for
          pixels 0 number_pixels getinterval
        } bind def

        /GrayPseudoClassPacket
        {
          %
          % Get a PseudoClass packet;  convert to grayscale.
          %
          % Parameters:
          %   index: index into the colormap.
          %   length: number of pixels minus one of this color (optional).
          %
          currentfile byte readhexstring pop 0 get
          /offset exch 3 mul def
          /color_packet colormap offset 3 getinterval def
          color_packet 0 get 0.299 mul
          color_packet 1 get 0.587 mul add
          color_packet 2 get 0.114 mul add
          cvi
          /gray_packet exch def
          compression 0 eq
          {
            /number_pixels 1 def
          }
          {
            currentfile byte readhexstring pop 0 get
            /number_pixels exch 1 add def
          } ifelse
          0 1 number_pixels 1 sub
          {
            pixels exch gray_packet put
          } for
          pixels 0 number_pixels getinterval
        } bind def

        /PseudoClassPacket
        {
          %
          % Get a PseudoClass packet.
          %
          % Parameters:
          %   index: index into the colormap.
          %   length: number of pixels minus one of this color (optional).
          %
          currentfile byte readhexstring pop 0 get
          /offset exch 3 mul def
          /color_packet colormap offset 3 getinterval def
          compression 0 eq
          {
            /number_pixels 3 def
          }
          {
            currentfile byte readhexstring pop 0 get
            /number_pixels exch 1 add 3 mul def
          } ifelse
          0 3 number_pixels 1 sub
          {
            pixels exch color_packet putinterval
          } for
          pixels 0 number_pixels getinterval
        } bind def

        /PseudoClassImage
        {
          %
          % Display a PseudoClass image.
          %
          % Parameters:
          %   class: 0-PseudoClass or 1-Grayscale.
          %
          currentfile buffer readline pop
          token pop /class exch def pop
          class 0 gt
          {
            currentfile buffer readline pop
            token pop /depth exch def pop
            /grays columns 8 add depth sub depth mul 8 idiv string def
            columns rows depth
            [
              columns 0 0
              rows neg 0 rows
            ]
            { currentfile grays readhexstring pop } image
          }
          {
            %
            % Parameters:
            %   colors: number of colors in the colormap.
            %   colormap: red, green, blue color packets.
            %
            currentfile buffer readline pop
            token pop /colors exch def pop
            /colors colors 3 mul def
            /colormap colors string def
            currentfile colormap readhexstring pop pop
            systemdict /colorimage known
            {
              columns rows 8
              [
                columns 0 0
                rows neg 0 rows
              ]
              { PseudoClassPacket } false 3 colorimage
            }
            {
              %
              % No colorimage operator;  convert to grayscale.
              %
              columns rows 8
              [
                columns 0 0
                rows neg 0 rows
              ]
              { GrayPseudoClassPacket } image
            } ifelse
          } ifelse
        } bind def

        /DisplayImage
        {
          %
          % Display a DirectClass or PseudoClass image.
          %
          % Parameters:
          %   x & y translation.
          %   x & y scale.
          %   label pointsize.
          %   image label.
          %   image columns & rows.
          %   class: 0-DirectClass or 1-PseudoClass.
          %   compression: 0-none or 1-RunlengthEncoded.
          %   hex color packets.
          %
          gsave
          /buffer 512 string def
          /byte 1 string def
          /color_packet 3 string def
          /pixels 768 string def

          currentfile buffer readline pop
          token pop /x exch def
          token pop /y exch def pop
          x y translate
          currentfile buffer readline pop
          token pop /x exch def
          token pop /y exch def pop
          currentfile buffer readline pop
          token pop /pointsize exch def pop
        """;

    /// <summary>After the definitions for the label.</summary>
    public const string Level1Epilog = """
          x y scale
          currentfile buffer readline pop
          token pop /columns exch def
          token pop /rows exch def pop
          currentfile buffer readline pop
          token pop /class exch def pop
          currentfile buffer readline pop
          token pop /compression exch def pop
          class 0 gt { PseudoClassImage } { DirectClassImage } ifelse
          grestore
        """;

    /// <summary>Up to the definitions for the label. "%s" stands for the filter.</summary>
    public const string Level2Prolog = """
        %%BeginProlog
        %
        % Display a color image.  The image is displayed in color on
        % Postscript viewers or printers that support color, otherwise
        % it is displayed as grayscale.
        %
        /DirectClassImage
        {
          %
          % Display a DirectClass image.
          %
          colorspace 0 eq
          {
            /DeviceRGB setcolorspace
            <<
              /ImageType 1
              /Width columns
              /Height rows
              /BitsPerComponent 8
              /Decode [0 1 0 1 0 1]
              /ImageMatrix [columns 0 0 rows neg 0 rows]
              compression 0 gt
              { /DataSource pixel_stream %s }
              { /DataSource pixel_stream %s } ifelse
            >> image
          }
          {
            /DeviceCMYK setcolorspace
            <<
              /ImageType 1
              /Width columns
              /Height rows
              /BitsPerComponent 8
              /Decode [1 0 1 0 1 0 1 0]
              /ImageMatrix [columns 0 0 rows neg 0 rows]
              compression 0 gt
              { /DataSource pixel_stream %s }
              { /DataSource pixel_stream %s } ifelse
            >> image
          } ifelse
        } bind def

        /PseudoClassImage
        {
          %
          % Display a PseudoClass image.
          %
          % Parameters:
          %   colors: number of colors in the colormap.
          %
          currentfile buffer readline pop
          token pop /colors exch def pop
          colors 0 eq
          {
            %
            % Image is grayscale.
            %
            currentfile buffer readline pop
            token pop /bits exch def pop
            /DeviceGray setcolorspace
            <<
              /ImageType 1
              /Width columns
              /Height rows
              /BitsPerComponent bits
              /Decode [0 1]
              /ImageMatrix [columns 0 0 rows neg 0 rows]
              compression 0 gt
              { /DataSource pixel_stream %s }
              {
                /DataSource pixel_stream %s
                <<
                   /K -1
                   /Columns columns
                   /Rows rows
                >> /CCITTFaxDecode filter
              } ifelse
            >> image
          }
          {
            %
            % Parameters:
            %   colormap: red, green, blue color packets.
            %
            /colormap colors 3 mul string def
            currentfile colormap readhexstring pop pop
            %
            % readline leaves a substring and a boolean on the stack; discard
            % both so the operand stack stays balanced (save/restore safe).
            %
            currentfile buffer readline pop pop
            [ /Indexed /DeviceRGB colors 1 sub colormap ] setcolorspace
            <<
              /ImageType 1
              /Width columns
              /Height rows
              /BitsPerComponent 8
              /Decode [0 255]
              /ImageMatrix [columns 0 0 rows neg 0 rows]
              compression 0 gt
              { /DataSource pixel_stream %s }
              { /DataSource pixel_stream %s } ifelse
            >> image
          } ifelse
        } bind def

        /DisplayImage
        {
          %
          % Display a DirectClass or PseudoClass image.
          %
          % Parameters:
          %   x & y translation.
          %   x & y scale.
          %   label pointsize.
          %   image label.
          %   image columns & rows.
          %   class: 0-DirectClass or 1-PseudoClass.
          %   colorspace: 0-RGB or 1-CMYK.
          %   compression: 0-RLECompression or 1-NoCompression.
          %   hex color packets.
          %
          gsave
          /buffer 512 string def
          /pixel_stream currentfile def

          currentfile buffer readline pop
          token pop /x exch def
          token pop /y exch def pop
          x y translate
          currentfile buffer readline pop
          token pop /x exch def
          token pop /y exch def pop
          currentfile buffer readline pop
          token pop /pointsize exch def pop
        """;

    /// <summary>After the definitions for the label.</summary>
    public const string Level2Epilog = """
          x y scale
          currentfile buffer readline pop
          token pop /columns exch def
          token pop /rows exch def pop
          currentfile buffer readline pop
          token pop /class exch def pop
          currentfile buffer readline pop
          token pop /colorspace exch def pop
          currentfile buffer readline pop
          token pop /compression exch def pop
          class 0 gt { PseudoClassImage } { DirectClassImage } ifelse
          grestore
        """;

    /// <summary>Up to the definitions for the label.</summary>
    public const string Level3Prolog = """
        /ByteStreamDecodeFilter
        {
          /z exch def
          /r exch def
          /c exch def
          z 0 eq { /ASCII85Decode filter } if
          z 1 eq
          {
            <<
              /K -1
              /Columns c
              /Rows r
            >>
            /CCITTFaxDecode filter
          } if
          z 2 eq { /DCTDecode filter } if
          z 3 eq { /LZWDecode filter } if
          z 4 eq { /RunLengthDecode filter } if
          z 5 eq { /FlateDecode filter } if
        } bind def

        /DirectClassImageDict
        {
          colorspace 0 eq
          {
            /DeviceRGB setcolorspace
            <<
              /ImageType 1
              /Width columns
              /Height rows
              /BitsPerComponent 8
              /DataSource pixel_stream
              /MultipleDataSources false
              /ImageMatrix [columns 0 0 rows neg 0 rows]
              /Decode [0 1 0 1 0 1]
            >>
          }
          {
            /DeviceCMYK setcolorspace
            <<
              /ImageType 1
              /Width columns
              /Height rows
              /BitsPerComponent 8
              /DataSource pixel_stream
              /MultipleDataSources false
              /ImageMatrix [columns 0 0 rows neg 0 rows]
              /Decode
                compression 2 eq
                { [1 0 1 0 1 0 1 0] }
                { [0 1 0 1 0 1 0 1] }
                ifelse
            >>
          }
          ifelse
        } bind def

        /PseudoClassImageDict
        {
          % Colors in colormap image.
          currentfile buffer readline pop
          token pop /colors exch def pop
          colors 0 eq
          {
            % Depth of grayscale image.
            currentfile buffer readline pop
            token pop /bits exch def pop
            /DeviceGray setcolorspace
            <<
              /ImageType 1
              /Width columns
              /Height rows
              /BitsPerComponent bits
              /Decode [0 1]
              /ImageMatrix [columns 0 0 rows neg 0 rows]
              /DataSource pixel_stream
            >>
          }
          {
            % RGB colormap.
            /colormap colors 3 mul string def
            compression 0 eq
            { currentfile /ASCII85Decode filter colormap readstring pop pop }
            { currentfile colormap readstring pop pop }
            ifelse
            [ /Indexed /DeviceRGB colors 1 sub colormap ] setcolorspace
            <<
              /ImageType 1
              /Width columns
              /Height rows
              /BitsPerComponent 8
              /Decode [0 255]
              /ImageMatrix [columns 0 0 rows neg 0 rows]
              /DataSource pixel_stream
            >>
          }
          ifelse
        } bind def

        /NonMaskedImageDict
        {
          class 1 eq
          { PseudoClassImageDict }
          { DirectClassImageDict }
          ifelse
        } bind def

        /MaskedImageDict
        {
          <<
            /ImageType 3
            /InterleaveType 3
            /DataDict NonMaskedImageDict
            /MaskDict
            <<
              /ImageType 1
              /Width columns
              /Height rows
              /BitsPerComponent 1
              /DataSource mask_stream
              /MultipleDataSources false
              /ImageMatrix [ columns 0 0 rows neg 0 rows]
              /Decode [ 0 1 ]
            >>
          >>
        } bind def

        /ClipImage
        {} def

        /DisplayImage
        {
          gsave
          /buffer 512 string def
          % Translation.
          currentfile buffer readline pop
          token pop /x exch def
          token pop /y exch def pop
          x y translate
          % Image size and font size.
          currentfile buffer readline pop
          token pop /x exch def
          token pop /y exch def pop
          currentfile buffer readline pop
          token pop /pointsize exch def pop
        """;

    /// <summary>After the definitions for the label.</summary>
    public const string Level3Epilog = """
          x y scale
          % Clipping path.
          currentfile buffer readline pop
          token pop /clipped exch def pop
          % Showpage.
          currentfile buffer readline pop
          token pop /sp exch def pop
          % Image pixel size.
          currentfile buffer readline pop
          token pop /columns exch def
          token pop /rows exch def pop
          % Colorspace (RGB/CMYK).
          currentfile buffer readline pop
          token pop /colorspace exch def pop
          % Transparency.
          currentfile buffer readline pop
          token pop /alpha exch def pop
          % Stencil mask?
          currentfile buffer readline pop
          token pop /stencil exch def pop
          % Image class (direct/pseudo).
          currentfile buffer readline pop
          token pop /class exch def pop
          % Compression type.
          currentfile buffer readline pop
          token pop /compression exch def pop
          % Clip and render.
          /pixel_stream currentfile columns rows compression ByteStreamDecodeFilter def
          clipped { ClipImage } if
          alpha stencil not and
          { MaskedImageDict mask_stream resetfile }
          { NonMaskedImageDict }
          ifelse
          stencil { 0 setgray imagemask } { image } ifelse
          grestore
          sp { showpage } if
        } bind def
        """;
}
