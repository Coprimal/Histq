//! A scrolled list of rows of one height that draws only the rows in view. It is one widget: no row has its own.

use std::ops::Range;

use gtk::prelude::*;
use gtk::subclass::prelude::*;
use gtk::{gdk, glib, graphene, gsk};

use crate::palette::SURFACE;

/// The time of one `snapshot`, in microseconds of the monotonic clock.
#[derive(Clone, Copy)]
pub struct Draw {
    pub start: i64,
    pub end: i64,
}

/// What a canvas shows.
pub trait Rows {
    fn count(&self) -> usize;
    fn row_height(&self) -> f32;
    /// Draws the rows in view, the first one at the top of `snapshot`.
    fn draw(&mut self, canvas: &Canvas, snapshot: &gtk::Snapshot, rows: Range<usize>);
}

glib::wrapper! {
    pub struct Canvas(ObjectSubclass<imp::Canvas>)
        @extends gtk::Widget,
        @implements gtk::Accessible, gtk::Buildable, gtk::ConstraintTarget;
}

impl Canvas {
    pub fn new() -> Self {
        let canvas: Self = glib::Object::builder()
            .property("hexpand", true)
            .property("vexpand", true)
            .property("overflow", gtk::Overflow::Hidden)
            .build();
        let wheel = gtk::EventControllerScroll::new(gtk::EventControllerScrollFlags::VERTICAL);
        wheel.connect_scroll(glib::clone!(
            #[weak]
            canvas,
            #[upgrade_or]
            glib::Propagation::Proceed,
            move |wheel, _, dy| {
                let step = match wheel.unit() {
                    gdk::ScrollUnit::Wheel => 3.0 * canvas.row_height(),
                    _ => 1.0,
                };
                canvas.scroll_by(dy * step);
                glib::Propagation::Stop
            }
        ));
        canvas.add_controller(wheel);
        canvas
    }

    pub fn set_rows(&self, rows: impl Rows + 'static) {
        self.imp().rows.replace(Some(Box::new(rows)));
        self.imp().top.set(0.0);
        self.queue_draw();
    }

    pub fn row_height(&self) -> f64 {
        let rows = self.imp().rows.borrow();
        rows.as_ref().map_or(0.0, |rows| rows.row_height().into())
    }

    /// The height of all rows.
    pub fn content_height(&self) -> f64 {
        let rows = self.imp().rows.borrow();
        rows.as_ref().map_or(0.0, |rows| {
            rows.count() as f64 * f64::from(rows.row_height())
        })
    }

    fn last_top(&self) -> f64 {
        (self.content_height() - f64::from(self.height())).max(0.0)
    }

    pub fn is_at_top(&self) -> bool {
        self.imp().top.get() <= 0.0
    }

    pub fn is_at_end(&self) -> bool {
        self.imp().top.get() >= self.last_top()
    }

    pub fn scroll_by(&self, distance: f64) {
        let top = &self.imp().top;
        top.set((top.get() + distance).clamp(0.0, self.last_top()));
        self.queue_draw();
    }

    fn append_scroll_bar(&self, snapshot: &gtk::Snapshot) {
        let (view, content) = (f64::from(self.height()), self.content_height());
        if content <= view {
            return;
        }
        let height = (view * view / content).max(32.0);
        let y = (view - height) * self.imp().top.get() / (content - view);
        let bounds = graphene::Rect::new(self.width() as f32 - 10.0, y as f32, 6.0, height as f32);
        snapshot.push_rounded_clip(&gsk::RoundedRect::from_rect(bounds, 3.0));
        snapshot.append_color(&gdk::RGBA::new(1.0, 1.0, 1.0, 0.3), &bounds);
        snapshot.pop();
    }

    /// The draws since the last call.
    pub fn take_draws(&self) -> Vec<Draw> {
        self.imp().draws.take()
    }
}

mod imp {
    use std::cell::{Cell, RefCell};

    use super::*;

    #[derive(Default)]
    pub struct Canvas {
        pub rows: RefCell<Option<Box<dyn Rows>>>,
        pub top: Cell<f64>,
        pub draws: RefCell<Vec<Draw>>,
    }

    #[glib::object_subclass]
    impl ObjectSubclass for Canvas {
        const NAME: &'static str = "HistqCanvas";
        type Type = super::Canvas;
        type ParentType = gtk::Widget;
    }

    impl ObjectImpl for Canvas {}

    impl WidgetImpl for Canvas {
        fn snapshot(&self, snapshot: &gtk::Snapshot) {
            let start = glib::monotonic_time();
            let canvas = self.obj();
            let (width, height) = (canvas.width() as f32, canvas.height() as f32);
            snapshot.append_color(&SURFACE, &graphene::Rect::new(0.0, 0.0, width, height));
            if let Some(rows) = self.rows.borrow_mut().as_mut() {
                let (row, top) = (f64::from(rows.row_height()), self.top.get());
                let first = (top / row) as usize;
                let end = ((top + f64::from(height)) / row).ceil() as usize;
                snapshot.save();
                let y = first as f64 * row - top;
                snapshot.translate(&graphene::Point::new(0.0, y as f32));
                rows.draw(&canvas, snapshot, first..end.min(rows.count()));
                snapshot.restore();
            }
            canvas.append_scroll_bar(snapshot);
            let end = glib::monotonic_time();
            self.draws.borrow_mut().push(Draw { start, end });
        }
    }
}
