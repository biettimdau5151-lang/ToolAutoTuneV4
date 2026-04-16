using NAudio.Midi;
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace AutoTuneTool
{
    public class HelpsUtiliti
    {

        private string MidiToRetuneSpeed(double midiVal)
        {
            double val = 400.0 - (midiVal / 127.0) * 400.0;
            return val.ToString("0");
        }

        // Flex-Tune: MIDI 0 = 0, MIDI 127 = 100
        private string MidiToFlexTune(double midiVal)
        {
            double val = (midiVal / 127.0) * 100.0;
            return val.ToString("0");

        }
       
     


    }
}

    