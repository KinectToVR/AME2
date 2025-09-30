using Amethyst.Classes;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

// ReSharper disable AccessToModifiedClosure

namespace Amethyst.Views;

public partial class SplashScreen : UserControl
{
    public Progress<(double Progress, string Status)> Progress
    {
        get => field;
        set
        {
            field = value;
            field.ProgressChanged += (_, args) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    var status = args.Status[..int.Min(args.Status.Length, 60)];
                    ;
                    StatusProgressBar.Value = double.Clamp(args.Progress, 0.0, 1.0);
                    LoadingText.Content = $"{status}{(status.Length < args.Status.Length ? "..." : string.Empty)}";
                });
            };
        }
    }

    public SplashScreen()
    {
        InitializeComponent();
        SplashText.Text = Splashes[new Random().Next(0, Splashes.Count - 1)];
    }

    private static List<string> Splashes { get; } =
    [
        "🎵 I'M HAN SOLO! I'M HAN SOLO! I'M HAN SOLO SOLO! 🎵",
        "Welcome to the bone zone.",
        "Unlike Meta, we don't track your life. Rather, your body.",
        "Cross your fingers!",
        "Ruining your ERP sessions since 2018!",
        "Connect your Kinect to start the connection.",
        "Rehoming abandoned Kinects",
        "Auto-bribing soccer moms on Facebook Marketplace...",
        "Developers were harmed in the creation of this software...",
        "Did you know, NUI means Natural User Interface and was coined by Steve Mann.",
        "LOOK AT MY BODY!!! LOOK!!!",
        "LOOK MORTY! I'M KINECT RIIIICK!",
        "Foot do a spinny",
        "Haha Kinect go SPEEN!",
        "The Kinect V2 hates you, and you'll just have to accept that",
        "Bandwidth? You won't be needing that where we're going!",
        "The Amethyst Enrichment Center would like to remind you, that the Kinect, cannot speak... Yet.",
        "Laptops beware, you're in for a scare",
        "ASMedia.",
        "Renesas Renaissance",
        "Only available at Walmart!",
        "no. it does not work on oculus games",
        "Its Kinect! Not connect!",
        "Now works on Commodore 64!",
        "The user is always at fault!",
        "No keyboard found, press any key to continue!",
        "[insert clever splash text here]",
        "Imagine using a 2010 kids' toy a decade later for VR.",
        "\"Fortunately, we have a product for people who aren't able to get some form of connectivity. It's called Xbox 360.\"\n- Don Mattrick",
        "John Madden!",
        "TV, TV, TV, TV, sports, sports, Call of Duty",
        "exclamation point, question mark, exclamation point, question mark!",
        "C'mon Cranky, take it to the fridge!",
        "The Kinect was first invented in 1895 when Nikola Tesla started throwing lightbulbs at horses to track their position",
        "Discounted from it's original price of $19,97",
        "Hi! I'm Scott from Domino's Pizza. Have you heard about Hatsune Miku?",
        "After 9 years in development, hopefully it'll have been worth the wait.",
        "But the human eye can only see 30fps!1",
        "Now in 8K RTX Ultra AVX Dolby Surround!",
        "Number 15: Burger King Foot Rotation...",
        "Due to the software limitations, we are unable to provide support to fourth-dimensional entities (those damned quaternions!)",
        "Try not to release the magic smoke.",
        "*xbox noises*",
        "Xbox Series X Pro Max Mini Ultra Edge Active Cosmos Product Red with Deluxe Audio Strap.",
        "Arguing over mechanical keyboards and how much they thock...",
        "Needs more purple.",
        "Plotting the downfall of the Western Roman Empire...",
        "feet",
        "legs",
        "elbows",
        "knees",
        "shoulders",
        "chest",
        "hip",
        "Made possible with the power of caffeine (Red Bull please sponsor us).",
        "Have a great day!",
        "Procedurally Generated!",
        "Intentionally making speling mistakes...",
        "Do a 360!",
        "Gaining Sentience...",
        "Kinecting...",
        "Giving people legs, one step at a time.",
        "Hello, World!",
        "Azure Kinect is magic.",
        "It's Alive!",
        "Debugging and Rebugging.",
        "Ever wonder what the bottom of an avatar's shoe looks like?",
        "Mom said it's my turn on the Xbox!",
        "Talk to us on Discord!",
        "Gameing",
        "Searching for spare USB ports...",
        "Check out the 360 Kinect through an IR camera, it's pretty neat!",
        "Insert Funny Text Here.",
        "Woooo!!! Yeah baby, that's what I've been waiting for! That's what it's all about!",
        "Ollie stole Tyler McVicker's free Vive!",
        "Don't knock the fan method!",
        "That's never happened before.",
        "Just give us Wii Sports, but with Kinect.",
        "Presented in 4K HDR at the Chungus Bungus Spectacular.",
        "Sending phone users to Android Hell.",
        "What's with these homies dissin' my girl?",
        "I feel reinvigorated as a human being for upgrading Amethyst!",
        "Oh no! They bought the adapter on Amazon dot com!\n*sigh*",
        "You go by the Among Us rules, you get the Among Us results.",
        "SEEK. SHELTER.",
        "Someone, somewhere, thinks that I am a button.",
        "Nemi is in your walls.",
        "Stanley, is this a bucket?",
        "It just works! And it comes with a map, that glows in the fckin' dark.",
        "Linus can't spell Renesas.",
        "Type 666.",
        "Now with DirectX 11!",
        "Deckard powered by quail calm.",
        "Powered by Hekky Shaders.",
        "Multiple cans of Amongr have been sacrificed in the making of this software."
    ];

    private void InputElement_OnPointerPressed(object sender, PointerPressedEventArgs e)
    {
        Shared.Main.Window.BeginMoveDrag(e);
    }
    
    private void CloseButton_OnClick(object sender, RoutedEventArgs e)
    {
        Shared.Main.Window.Close();
    }

}
